using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

// Resolution quality is the share of eligible hops that resolve to one node. This
// detector compares the latest two completed UTC hours with the same clock hours on
// the previous seven days, separately for each region and path-prefix width. A warning
// needs enough hops in both current hours and enough paired history, and the drop must
// hold in both hours. Unknown, pending, rejected, unsupported and excluded hops keep
// their own counts: only resolved, ambiguous, unknown and unresolved hops form the
// denominator. Missing or pruned hours, and too little history, make an open occurrence
// uncertain rather than healthy.
public class ResolutionDeclineManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : IResolutionDeclineManager
{
    private static readonly Duration Width = Duration.FromHours(1);

    // Two current hours against the same two clock hours on the prior seven days.
    private static readonly Duration CurrentWindow = Duration.FromHours(2);
    private const int BaselineWindowDays = 7;
    private const int MinimumBaselineDays = 3;

    // A fraction needs a meaningful denominator in every compared hour.
    private const long MinimumEligibleHops = 30;

    // A material drop must hold in both hours; recovery must bring both hours back.
    private const decimal MaterialDrop = 0.20m;
    private const decimal RecoveryMargin = 0.10m;

    // The report keeps the prefixes most likely to explain the decline.
    private const int PrefixLimit = 5;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var from = end - CurrentWindow;
        // Delivery and maintenance create one context per unit of work. This check is
        // one unit and must not share change tracking with either.
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
        // Evidence comes from one repeatable snapshot taken after the gates, so both
        // current hours and their history describe the same compacted state. A late
        // reception committed afterwards is deliberately invisible until the next check.
        await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await evidence.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        // Only open occurrences under the active prefix policy are ours. A finding for
        // another policy keeps its own evidence and is never closed from this run.
        var open = await database
            .ResolutionDeclineFindings.Where(finding =>
                finding.Open == true && finding.MinimumHopPrefixBytes == hops.MinimumBytes
            )
            .ToDictionaryAsync(
                finding => (finding.RegionCode, finding.PrefixBytes),
                cancellationToken
            );
        var window = await ReadWindowAsync(evidence, from, end, cancellationToken);
        var recovery = await ReadRecoveryAsync(evidence, window, open, cancellationToken);
        Evaluate(database, window, recovery, open, now, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // Only compacted, unpruned hours under the active prefix policy are readable. An
    // hour is readable only when every observer's stored quality detail is valid, so a
    // legacy or damaged detail makes the whole hour unknown instead of a measured zero.
    private async Task<Window> ReadWindowAsync(
        TrackingDbContext database,
        Instant from,
        Instant end,
        CancellationToken cancellationToken
    )
    {
        var currentStarts = new[] { from, from + Width };
        var days = new List<BaselineDay>(BaselineWindowDays);
        for (var offset = 1; offset <= BaselineWindowDays; offset++)
        {
            var first = from - Duration.FromDays(offset);
            days.Add(new(first, first + Width));
        }
        var starts = currentStarts
            .Concat(days.SelectMany(day => new[] { day.First, day.Second }))
            .Distinct()
            .ToArray();
        var hours = await ReadHoursAsync(database, starts, cancellationToken);
        var usable = days.Where(day =>
                hours.ContainsKey(day.First) && hours.ContainsKey(day.Second)
            )
            .ToArray();
        var currentComplete = currentStarts.All(hours.ContainsKey);
        return new Window(from, end, currentStarts, currentComplete, usable, hours);
    }

    // Only compacted, unpruned hours under the active policy and retained boundary
    // are readable. A legacy or damaged detail makes the whole hour unknown.
    private async Task<Dictionary<Instant, HourQuality>> ReadHoursAsync(
        TrackingDbContext database,
        Instant[] starts,
        CancellationToken cancellationToken
    )
    {
        var covered = TrafficCoverage
            .Complete(database)
            .Where(hour =>
                starts.Contains(hour.Start) && hour.MinimumHopPrefixBytes == hops.MinimumBytes
            );
        if (database.HistoryStart is { } cutoff)
        {
            covered = covered.Where(hour => hour.Start >= cutoff);
        }
        var complete = (
            await covered.Select(hour => hour.Start).ToArrayAsync(cancellationToken)
        ).ToHashSet();
        var pruned = (
            await database
                .TrafficPruningHours.Where(hour => starts.Contains(hour.Start))
                .Select(hour => hour.Start)
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
        var readable = complete.Where(start => !pruned.Contains(start)).ToArray();
        var rows =
            readable.Length == 0
                ? []
                : await database
                    .ObserverTrafficHours.AsNoTracking()
                    .Where(row => readable.Contains(row.Start))
                    .Select(row => new StoredQuality(row.Start, row.QualityDetail))
                    .ToArrayAsync(cancellationToken);
        var byStart = rows.ToLookup(row => row.Start);
        var hours = new Dictionary<Instant, HourQuality>(readable.Length);
        foreach (var start in readable)
        {
            var hour = new HourQuality();
            var valid = true;
            foreach (var row in byStart[start])
            {
                if (!PathQualityDetail.TryRead(row.Detail, hops.MinimumBytes, out var detail))
                {
                    valid = false;
                    break;
                }
                hour.Add(detail);
            }
            if (valid)
            {
                hours[start] = hour;
            }
        }
        return hours;
    }

    private async Task<Dictionary<(string Region, int PrefixBytes), FixedLevel>> ReadRecoveryAsync(
        TrackingDbContext database,
        Window window,
        IReadOnlyDictionary<(string Region, int PrefixBytes), ResolutionDeclineFinding> open,
        CancellationToken cancellationToken
    )
    {
        var subjects = open.Where(pair => !SameClockPair(window.From, pair.Value.From)).ToArray();
        if (subjects.Length == 0)
        {
            return [];
        }
        var starts = subjects
            .SelectMany(pair =>
                RecoveryStarts(pair.Value.From, window.From)
                    .SelectMany(start => new[] { start, start + Width })
            )
            .Distinct()
            .ToArray();
        var hours = await ReadHoursAsync(database, starts, cancellationToken);
        var levels = new Dictionary<(string Region, int PrefixBytes), FixedLevel>(subjects.Length);
        foreach (var (key, finding) in subjects)
        {
            var matched = RecoveryStarts(finding.From, window.From)
                .Where(start =>
                    hours.TryGetValue(start, out var first)
                    && hours.TryGetValue(start + Width, out var second)
                    && first.Width(key).Eligible >= MinimumEligibleHops
                    && second.Width(key).Eligible >= MinimumEligibleHops
                )
                .ToArray();
            if (matched.Length < MinimumBaselineDays)
            {
                levels[key] = new(false, 0m, 0m);
                continue;
            }
            var firstTotal = new Counts();
            var secondTotal = new Counts();
            foreach (var start in matched)
            {
                firstTotal.Merge(hours[start].Width(key));
                secondTotal.Merge(hours[start + Width].Width(key));
            }
            levels[key] = new(true, Fraction(firstTotal), Fraction(secondTotal));
        }
        return levels;
    }

    // The fixed level for a different clock pair is established only from days
    // before the original occurrence, so the occurrence cannot become its own
    // comparator.
    private static Instant[] RecoveryStarts(Instant originalFrom, Instant currentFrom)
    {
        var date = originalFrom.InUtc().Date;
        var time = currentFrom.InUtc().TimeOfDay;
        var starts = new SortedSet<Instant>();
        for (var offset = 1; offset <= BaselineWindowDays; offset++)
        {
            var day = date.PlusDays(-offset);
            var start = Instant.FromUtc(day.Year, day.Month, day.Day, time.Hour, time.Minute);
            // A late clock pair can cross midnight into the occurrence day.
            if (start + CurrentWindow > originalFrom)
            {
                start -= Duration.FromDays(1);
            }
            starts.Add(start);
        }
        return [.. starts];
    }

    private static bool SameClockPair(Instant left, Instant right) =>
        left.InUtc().TimeOfDay == right.InUtc().TimeOfDay;

    private void Evaluate(
        TrackingDbContext database,
        Window window,
        IReadOnlyDictionary<(string Region, int PrefixBytes), FixedLevel> recovery,
        IReadOnlyDictionary<(string Region, int PrefixBytes), ResolutionDeclineFinding> open,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        // Without both current hours and three paired days there is nothing to compare.
        // An existing occurrence stays open and uncertain; a new one is never claimed.
        if (!window.CurrentComplete || window.UsableDays.Length < MinimumBaselineDays)
        {
            MarkUnavailable(open.Values, now);
            return;
        }
        var keys = new HashSet<(string Region, int PrefixBytes)>(open.Keys);
        foreach (var start in window.CurrentStarts)
        {
            keys.UnionWith(window.Hours[start].Widths.Keys);
        }
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = open.GetValueOrDefault(key);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var measurement = Measure(window, key);
            if (measurement is null)
            {
                // Too few eligible hops for this region and width, or the history is not
                // comparable. Keep the last confirmed values and mark the gap.
                if (finding is not null)
                {
                    finding.CheckedAt = now;
                    finding.CoverageUnknown = true;
                }
                continue;
            }
            if (finding is null)
            {
                // A group that is not materially below its own history is ordinary.
                if (!measurement.Low)
                {
                    continue;
                }
                database.ResolutionDeclineFindings.Add(
                    new ResolutionDeclineFinding
                    {
                        Id = GuidV7.Create(clock),
                        RegionCode = key.Region,
                        PrefixBytes = key.PrefixBytes,
                        MinimumHopPrefixBytes = hops.MinimumBytes,
                        BaselineDays = measurement.BaselineDays,
                        FirstBaselineRate = measurement.FirstBaselineRate,
                        SecondBaselineRate = measurement.SecondBaselineRate,
                        Open = true,
                        DetectedAt = now,
                        CheckedAt = now,
                        From = window.From,
                        To = window.End,
                        BaselineFrom = measurement.BaselineFrom,
                        BaselineTo = measurement.BaselineTo,
                        CoverageUnknown = false,
                        Current = measurement.Current,
                        Baseline = measurement.Baseline,
                        Prefixes = measurement.Prefixes,
                        NewCollisions = measurement.NewCollisions,
                    }
                );
                continue;
            }
            // Recovery must hold against the comparable rolling history and against
            // the original confirmed level for the same clock hours. A period of
            // sustained decline must not become its own baseline.
            var rollingRecovered =
                measurement.CurrentFirstRate >= measurement.FirstBaselineRate - RecoveryMargin
                && measurement.CurrentSecondRate >= measurement.SecondBaselineRate - RecoveryMargin;
            FixedLevel original;
            if (SameClockPair(window.From, finding.From))
            {
                original = new(true, finding.FirstBaselineRate, finding.SecondBaselineRate);
            }
            else if (!recovery.TryGetValue(key, out var level) || level is not { Available: true })
            {
                // No matching baseline before the occurrence can establish the fixed
                // level for this clock pair, so recovery is unknown rather than true.
                finding.CheckedAt = now;
                finding.CoverageUnknown = true;
                continue;
            }
            else
            {
                original = level;
            }
            var recovered =
                rollingRecovered
                && measurement.CurrentFirstRate >= original.FirstRate - RecoveryMargin
                && measurement.CurrentSecondRate >= original.SecondRate - RecoveryMargin;
            finding.CheckedAt = now;
            finding.CoverageUnknown = false;
            if (recovered)
            {
                // The confirmed period, counts, rates and prefixes stay for history.
                finding.Open = null;
                finding.RecoveredAt = now;
            }
        }
    }

    // Baseline counts are exact totals over the paired days that carry enough hops
    // for this region and width. Unrelated busy widths and regions cannot stand in
    // for a missing baseline of the same key.
    private static Measurement? Measure(Window window, (string Region, int PrefixBytes) key)
    {
        var hours = window.Hours;
        var first = hours[window.CurrentStarts[0]];
        var second = hours[window.CurrentStarts[1]];
        var currentFirst = first.Width(key);
        var currentSecond = second.Width(key);
        if (!MeetsEligibility(currentFirst.Eligible, currentSecond.Eligible))
        {
            return null;
        }
        // A baseline day only counts when both of its matching clock hours carry
        // enough hops for this key. Three such paired days are required.
        var matched = window
            .UsableDays.Where(day =>
                hours[day.First].Width(key).Eligible >= MinimumEligibleHops
                && hours[day.Second].Width(key).Eligible >= MinimumEligibleHops
            )
            .ToArray();
        if (matched.Length < MinimumBaselineDays)
        {
            return null;
        }
        var baselineFirst = new Counts();
        var baselineSecond = new Counts();
        var baselineTotal = new Counts();
        foreach (var day in matched)
        {
            baselineFirst.Merge(hours[day.First].Width(key));
            baselineSecond.Merge(hours[day.Second].Width(key));
            baselineTotal.Merge(hours[day.First].Width(key));
            baselineTotal.Merge(hours[day.Second].Width(key));
        }
        var baselineFirstFraction = Fraction(baselineFirst);
        var baselineSecondFraction = Fraction(baselineSecond);
        var currentFirstFraction = Fraction(currentFirst);
        var currentSecondFraction = Fraction(currentSecond);
        var low = MateriallyDropped(
            currentFirstFraction,
            currentSecondFraction,
            baselineFirstFraction,
            baselineSecondFraction
        );
        var current = Counts.Combine(currentFirst, currentSecond);
        var baselineHours = matched.SelectMany(day =>
            new[] { hours[day.First], hours[day.Second] }
        );
        var currentAmbiguous = Prefixes(
            [first, second],
            key.Region,
            key.PrefixBytes,
            missing: false
        );
        var currentMissing = Prefixes([first, second], key.Region, key.PrefixBytes, missing: true);
        var baselineAmbiguous = Prefixes(
            baselineHours,
            key.Region,
            key.PrefixBytes,
            missing: false
        );
        var baselineMissing = Prefixes(baselineHours, key.Region, key.PrefixBytes, missing: true);
        // Legacy summaries can carry unknown and unresolved hops without a missing
        // breakdown. A baseline with an incomplete breakdown must not make an old
        // missing prefix look new.
        var currentMissingTotal = first.MissingFor(key) + second.MissingFor(key);
        var baselineMissingTotal = matched.Sum(day =>
            hours[day.First].MissingFor(key) + hours[day.Second].MissingFor(key)
        );
        var missingComplete =
            currentMissingTotal == current.Unknown + current.Unresolved
            && baselineMissingTotal == baselineTotal.Unknown + baselineTotal.Unresolved;
        var (prefixes, newCollisions) = Report(
            currentAmbiguous,
            currentMissing,
            baselineAmbiguous,
            baselineMissing,
            current,
            baselineTotal,
            missingComplete
        );
        return new Measurement(
            low,
            currentFirstFraction,
            currentSecondFraction,
            baselineFirstFraction,
            baselineSecondFraction,
            matched.Length,
            matched.Min(day => day.First),
            matched.Max(day => day.Second) + Width,
            current.Snapshot(),
            baselineTotal.Snapshot(),
            prefixes,
            newCollisions
        );
    }

    // Stored hop prefixes are hexadecimal, so a matching width has exactly two
    // characters per byte. Prefixes from other widths belong to another finding.
    private static Dictionary<string, PrefixCount> Prefixes(
        IEnumerable<HourQuality> hours,
        string region,
        int prefixBytes,
        bool missing
    )
    {
        var prefixes = new Dictionary<string, PrefixCount>(StringComparer.Ordinal);
        foreach (var hour in hours)
        {
            foreach (var ((code, prefix), item) in missing ? hour.Missing : hour.Prefixes)
            {
                if (code != region || prefix.Length != prefixBytes * 2)
                {
                    continue;
                }
                if (!prefixes.TryGetValue(prefix, out var found))
                {
                    prefixes[prefix] = found = new();
                }
                found.Count += item.Count;
                found.Candidates.UnionWith(item.Candidates);
            }
        }
        return prefixes;
    }

    // Prefixes from both categories are combined before ranking, so one prefix is
    // reported once. Ranking uses the increase in share of eligible hops, so a large
    // unchanged prefix cannot hide a new one. Missing and unresolved prefixes count
    // as affected but can never suggest a collision.
    private static (string[] Prefixes, string[] NewCollisions) Report(
        Dictionary<string, PrefixCount> currentAmbiguous,
        Dictionary<string, PrefixCount> currentMissing,
        Dictionary<string, PrefixCount> baselineAmbiguous,
        Dictionary<string, PrefixCount> baselineMissing,
        Counts current,
        Counts baseline,
        bool missingComplete
    )
    {
        var currentCombined = Combine(currentAmbiguous, currentMissing, missingComplete);
        var baselineCombined = Combine(baselineAmbiguous, baselineMissing, missingComplete);
        var affected = new List<Affected>(currentCombined.Count);
        foreach (var (prefix, item) in currentCombined)
        {
            var increase =
                Share(item.Count, current.Eligible)
                - Share(baselineCombined.GetValueOrDefault(prefix)?.Count ?? 0, baseline.Eligible);
            if (increase > 0m)
            {
                affected.Add(new(prefix, increase, item.Ambiguous));
            }
        }
        var top = affected
            .OrderByDescending(item => item.Increase)
            .ThenBy(item => item.Prefix, StringComparer.Ordinal)
            .Take(PrefixLimit)
            .ToArray();
        var baselineSeen = baselineAmbiguous
            .Keys.Union(baselineMissing.Keys, StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        return (
            [.. top.Select(item => item.Prefix)],
            [
                .. top.Where(item =>
                        item.Collision
                        && !baselineSeen.Contains(item.Prefix)
                        && currentCombined[item.Prefix].Candidates.Count > 1
                    )
                    .Select(item => item.Prefix),
            ]
        );
    }

    private static Dictionary<string, CombinedPrefix> Combine(
        Dictionary<string, PrefixCount> ambiguous,
        Dictionary<string, PrefixCount> missing,
        bool includeMissing
    )
    {
        var combined = new Dictionary<string, CombinedPrefix>(StringComparer.Ordinal);
        foreach (var (prefix, item) in ambiguous)
        {
            combined[prefix] = new(item.Count, item.Candidates, true);
        }
        if (!includeMissing)
        {
            return combined;
        }
        foreach (var (prefix, item) in missing)
        {
            if (!combined.TryGetValue(prefix, out var found))
            {
                combined[prefix] = found = new(0, [], false);
            }
            found.Count += item.Count;
        }
        return combined;
    }

    private static decimal Share(long count, long eligible) =>
        eligible == 0 ? 0m : (decimal)count / eligible;

    private static decimal Fraction(Counts counts) =>
        counts.Eligible == 0 ? 0m : (decimal)counts.Resolved / counts.Eligible;

    internal static bool MeetsEligibility(long firstEligible, long secondEligible) =>
        firstEligible >= MinimumEligibleHops && secondEligible >= MinimumEligibleHops;

    // Resolution has materially dropped only when both compared hours fall at least
    // twenty points below their matching clock hour in the baseline.
    internal static bool MateriallyDropped(
        decimal currentFirst,
        decimal currentSecond,
        decimal baselineFirst,
        decimal baselineSecond
    ) =>
        currentFirst <= baselineFirst - MaterialDrop
        && currentSecond <= baselineSecond - MaterialDrop;

    private static void MarkUnavailable(IEnumerable<ResolutionDeclineFinding> open, Instant now)
    {
        foreach (var finding in open)
        {
            if (finding.CheckedAt <= now)
            {
                finding.CheckedAt = now;
                finding.CoverageUnknown = true;
            }
        }
    }

    private record Window(
        Instant From,
        Instant End,
        Instant[] CurrentStarts,
        bool CurrentComplete,
        BaselineDay[] UsableDays,
        Dictionary<Instant, HourQuality> Hours
    );

    private record BaselineDay(Instant First, Instant Second);

    private record StoredQuality(Instant Start, string? Detail);

    private record Affected(string Prefix, decimal Increase, bool Collision);

    private record FixedLevel(bool Available, decimal FirstRate, decimal SecondRate);

    private record Measurement(
        bool Low,
        decimal CurrentFirstRate,
        decimal CurrentSecondRate,
        decimal FirstBaselineRate,
        decimal SecondBaselineRate,
        int BaselineDays,
        Instant BaselineFrom,
        Instant BaselineTo,
        ResolutionCounts Current,
        ResolutionCounts Baseline,
        string[] Prefixes,
        string[] NewCollisions
    );

    private class HourQuality
    {
        public Dictionary<(string Region, int Width), Counts> Widths { get; } = [];

        public Dictionary<(string Region, string Prefix), PrefixCount> Prefixes { get; } = [];

        public Dictionary<(string Region, string Prefix), PrefixCount> Missing { get; } = [];

        public Dictionary<(string Region, int PrefixBytes), long> MissingTotals { get; } = [];

        public Counts Width((string Region, int PrefixBytes) key) =>
            Widths.TryGetValue(key, out var counts) ? counts : new();

        public long MissingFor((string Region, int PrefixBytes) key) =>
            MissingTotals.GetValueOrDefault(key);

        public void Add(PathQualityDetail.Detail detail)
        {
            foreach (var region in detail.Regions)
            {
                foreach (var width in region.Widths)
                {
                    var key = (region.Code, width.Width);
                    if (!Widths.TryGetValue(key, out var counts))
                    {
                        Widths[key] = counts = new();
                    }
                    counts.Add(width);
                }
                foreach (var item in region.Ambiguous)
                {
                    var key = (region.Code, item.Prefix);
                    if (!Prefixes.TryGetValue(key, out var prefix))
                    {
                        Prefixes[key] = prefix = new();
                    }
                    prefix.Count += item.Count;
                    prefix.Candidates.UnionWith(item.CandidateIds);
                }
                foreach (var item in region.Missing)
                {
                    var key = (region.Code, item.Prefix);
                    if (!Missing.TryGetValue(key, out var prefix))
                    {
                        Missing[key] = prefix = new();
                    }
                    prefix.Count += item.Count;
                    if (item.Prefix.Length % 2 == 0)
                    {
                        var totalKey = (region.Code, item.Prefix.Length / 2);
                        MissingTotals[totalKey] =
                            MissingTotals.GetValueOrDefault(totalKey) + item.Count;
                    }
                }
            }
        }
    }

    private class PrefixCount
    {
        public long Count { get; set; }
        public HashSet<Guid> Candidates { get; } = [];
    }

    private class CombinedPrefix(long count, HashSet<Guid> candidates, bool ambiguous)
    {
        public long Count { get; set; } = count;
        public HashSet<Guid> Candidates { get; } = candidates;
        public bool Ambiguous { get; } = ambiguous;
    }

    private class Counts
    {
        public long Resolved { get; set; }
        public long Ambiguous { get; set; }
        public long Unknown { get; set; }
        public long Unresolved { get; set; }
        public long Pending { get; set; }
        public long Rejected { get; set; }
        public long Unsupported { get; set; }
        public long Excluded { get; set; }

        // This is the UI's eligible denominator: only adjudicated path hops.
        public long Eligible => Resolved + Ambiguous + Unknown + Unresolved;

        public void Add(WidthQuality width)
        {
            Resolved += width.Resolved;
            Ambiguous += width.Ambiguous;
            Unknown += width.Unknown;
            Unresolved += width.Unresolved;
            Pending += width.Pending;
            Rejected += width.Rejected;
            Unsupported += width.Unsupported;
            Excluded += width.Excluded;
        }

        public void Merge(Counts other)
        {
            Resolved += other.Resolved;
            Ambiguous += other.Ambiguous;
            Unknown += other.Unknown;
            Unresolved += other.Unresolved;
            Pending += other.Pending;
            Rejected += other.Rejected;
            Unsupported += other.Unsupported;
            Excluded += other.Excluded;
        }

        public static Counts Combine(Counts first, Counts second)
        {
            var total = new Counts();
            total.Merge(first);
            total.Merge(second);
            return total;
        }

        public ResolutionCounts Snapshot() =>
            new()
            {
                Resolved = Resolved,
                Ambiguous = Ambiguous,
                Unknown = Unknown,
                Unresolved = Unresolved,
                Pending = Pending,
                Rejected = Rejected,
                Unsupported = Unsupported,
                Excluded = Excluded,
            };
    }
}
