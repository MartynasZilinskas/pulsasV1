using System.Data;
using System.Numerics;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A repeater can stay powered and heard while one of its directed neighbour links
// disappears. The detector compares the last complete day with the preceding week and
// only warns when the link was persistent, both ends are still active and the completed
// hourly summaries cover enough of both windows.
public class LinkDeclineManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : ILinkDeclineManager
{
    private static readonly Duration RecentWindow = Duration.FromHours(24);
    private static readonly Duration BaselineWindow = Duration.FromHours(168);

    // One batch is one unit of work with one pair of coordination locks, so the
    // network-wide identity lock is never held for the whole link catalogue.
    private const int BatchSize = 256;

    // A short lived link never becomes a finding, and a direction that appears only
    // in the recent window has no usual behaviour to lose.
    private const int MinimumBaselineActiveHours = 12;
    private const int MinimumBaselineActiveDays = 3;

    // Three quarters of each window must be readable from completed, policy-matching
    // hour summaries. A gap makes the direction unknown instead of lost or recovered.
    private const int MinimumRecentCoveredHours = 18;
    private const int MinimumBaselineCoveredHours = 126;

    // A material drop must fall well below the weekly share, and recovery needs more
    // than one isolated hour back at half of that share.
    private const double MaterialDropFraction = 0.25;
    private const double HealthyFraction = 0.5;
    private const int MinimumHealthyHours = 2;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var from = end - RecentWindow;
        var baselineFrom = from - BaselineWindow;
        Guid? after = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Delivery and maintenance create one context per unit of work. A batch is
            // one unit of work and must not share change tracking with either.
            await using var database = await databases.CreateDbContextAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            await IdentityGate.AcquireAsync(database, false, cancellationToken);
            await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
            // Evidence comes from one repeatable snapshot taken after the gates. Hours
            // that change after this point are seen by the next check instead.
            await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
            await using var snapshot = await evidence.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
            var covered = await CoveredHoursAsync(evidence, baselineFrom, end, cancellationToken);
            var candidates = await CandidatesAsync(
                evidence,
                covered,
                hops.MinimumBytes,
                after,
                cancellationToken
            );
            if (candidates.Length == 0)
            {
                break;
            }
            await EvaluateAsync(
                database,
                evidence,
                candidates,
                now,
                from,
                end,
                baselineFrom,
                covered,
                cancellationToken
            );
            await database.SaveChangesAsync(cancellationToken);
            await snapshot.CommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            after = candidates[^1];
            if (candidates.Length < BatchSize)
            {
                break;
            }
        }
    }

    // Only hours that were summarised with the active prefix policy can be compared.
    // A pruned hour can never be rebuilt, and an hour with a late reception is
    // incomplete, so neither may turn missing detail into a radio failure.
    private async Task<Instant[]> CoveredHoursAsync(
        TrackingDbContext database,
        Instant from,
        Instant to,
        CancellationToken cancellationToken
    ) =>
        await TrafficCoverage
            .Complete(database)
            .Where(hour =>
                hour.Start >= from
                && hour.Start < to
                && hour.MinimumHopPrefixBytes == hops.MinimumBytes
                && hour.LinksCompletedAt != null
                && !database.TrafficPruningHours.Any(pruned => pruned.Start == hour.Start)
            )
            .Select(hour => hour.Start)
            .OrderBy(start => start)
            .ToArrayAsync(cancellationToken);

    // Keyset paging over the stable source identifiers. Open occurrences stay in the
    // catalogue even when their baseline hours have already been pruned.
    private static async Task<Guid[]> CandidatesAsync(
        TrackingDbContext database,
        Instant[] covered,
        int minimum,
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        var sources = database
            .LinkTrafficHours.AsNoTracking()
            .Where(row => covered.Contains(row.Start))
            .Select(row => row.FromNodeId)
            .Union(
                database
                    .LinkDeclineFindings.Where(finding =>
                        finding.Open == true && finding.MinimumHopPrefixBytes == minimum
                    )
                    .Select(finding => finding.FromNodeId)
            );
        if (after is { } cursor)
        {
            sources = sources.Where(source => source > cursor);
        }
        return await sources
            .OrderBy(source => source)
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);
    }

    private async Task EvaluateAsync(
        TrackingDbContext database,
        TrackingDbContext evidence,
        Guid[] candidates,
        Instant now,
        Instant from,
        Instant end,
        Instant baselineFrom,
        Instant[] covered,
        CancellationToken cancellationToken
    )
    {
        var starts = covered;
        // Directions are resolved exactly as the path readers resolve the stored
        // summaries, including moderation and ambiguous first-hop prefixes.
        var (restricted, unique) = await PathEvidenceManager.PrefixesAsync(
            evidence,
            hops.MinimumBytes,
            cancellationToken
        );
        var listeners = await PathEvidenceManager.ListenersAsync(evidence, cancellationToken);
        var hourIndex = new Dictionary<Instant, int>(starts.Length);
        for (var index = 0; index < starts.Length; index++)
        {
            hourIndex[starts[index]] = index;
        }
        var wordCount = (starts.Length + 63) / 64;
        // The matching rows are streamed and folded into per-direction hour bitsets,
        // so a busy hour never materialises every link-hour at once.
        var rows = evidence
            .LinkTrafficHours.AsNoTracking()
            .Where(row => starts.Contains(row.Start) && candidates.Contains(row.FromNodeId))
            .Select(row => new LinkRow(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                row.Start,
                row.Receptions,
                row.LastAt
            ))
            .AsAsyncEnumerable()
            .WithCancellation(cancellationToken);
        var links = new Dictionary<LinkKey, Accumulator>();
        var directionListeners = new Dictionary<LinkKey, HashSet<Guid>>();
        var endpointListeners = new Dictionary<Guid, HashSet<Guid>>();
        await foreach (var row in rows)
        {
            var direction = PathEvidenceManager.Resolve(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                restricted,
                unique,
                listeners
            );
            if (direction is not { To: { } target } resolved)
            {
                continue;
            }
            // A direction is owned by its source page. Association-only direct rows
            // never re-assess a direction outside its own batch.
            var owned = candidates.Contains(resolved.From);
            var key = new LinkKey(resolved.From, target, row.Evidence);
            if (owned && hourIndex.TryGetValue(row.Start, out var hour))
            {
                if (!links.TryGetValue(key, out var accumulator))
                {
                    links[key] = accumulator = new(wordCount);
                }
                accumulator.Include(hour, row.Receptions, row.LastAt);
            }
            // A direct advert names the observer that heard the advertiser. That
            // observer is both the receiver endpoint and the only honest coverage for
            // this shape of evidence.
            if (row.Evidence == LinkEvidenceKind.DirectAdvert && row.ListenerId is { } listener)
            {
                if (owned)
                {
                    if (!directionListeners.TryGetValue(key, out var heardBy))
                    {
                        directionListeners[key] = heardBy = [];
                    }
                    heardBy.Add(listener);
                }
                AddListener(endpointListeners, resolved.From, listener);
                AddListener(endpointListeners, target, listener);
            }
        }
        // An open occurrence is refreshed even when its direction no longer appears in
        // any covered hour.
        var openRows = await database
            .LinkDeclineFindings.Where(finding =>
                finding.Open == true
                && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                && candidates.Contains(finding.FromNodeId)
            )
            .ToArrayAsync(cancellationToken);
        var open = openRows.ToDictionary(finding => new LinkKey(
            finding.FromNodeId,
            finding.ToNodeId,
            finding.Evidence
        ));
        var keys = links.Keys.Concat(open.Keys).Distinct().ToArray();
        var endpointIds = keys.SelectMany(key => new[] { key.From, key.To }).Distinct().ToArray();
        // Every resolved endpoint needs its direct-advert listener association, even
        // when that endpoint is only a destination outside the current source batch.
        var endpointListenersById = listeners
            .Where(pair => endpointIds.Contains(pair.Value))
            .Select(pair => pair.Key)
            .ToArray();
        if (endpointIds.Length > 0)
        {
            var associations = evidence
                .LinkTrafficHours.AsNoTracking()
                .Where(row =>
                    starts.Contains(row.Start)
                    && row.Evidence == LinkEvidenceKind.DirectAdvert
                    && row.ListenerId != null
                    && (
                        endpointIds.Contains(row.FromNodeId)
                        || endpointListenersById.Contains(row.ListenerId.Value)
                    )
                )
                .Select(row => new LinkRow(
                    row.FromNodeId,
                    row.ToNodeId,
                    row.ListenerId,
                    row.Evidence,
                    row.FirstHopPrefix,
                    row.Start,
                    row.Receptions,
                    row.LastAt
                ))
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken);
            await foreach (var row in associations)
            {
                var direction = PathEvidenceManager.Resolve(
                    row.FromNodeId,
                    row.ToNodeId,
                    row.ListenerId,
                    row.Evidence,
                    row.FirstHopPrefix,
                    restricted,
                    unique,
                    listeners
                );
                if (
                    direction is not { To: { } target } resolved
                    || row.ListenerId is not { } listener
                )
                {
                    continue;
                }
                AddListener(endpointListeners, resolved.From, listener);
                AddListener(endpointListeners, target, listener);
            }
        }
        var recentStarts = starts.Where(start => start >= from).ToArray();
        var baselineStarts = starts.Where(start => start < from).ToArray();
        var baselineEnd = baselineStarts.Length;
        var dayBits = DayBits(starts);
        var observerHours = await ObserverHoursAsync(evidence, starts, from, cancellationToken);
        var activity = await ActivityAsync(evidence, endpointIds, recentStarts, cancellationToken);
        // A listener endpoint proves its own activity through its observer summaries.
        activity.UnionWith(
            observerHours
                .Where(pair => pair.Value.Recent > 0 && listeners.ContainsKey(pair.Key))
                .Select(pair => listeners[pair.Key])
        );
        var recentCovered = recentStarts.Length >= MinimumRecentCoveredHours;
        var baselineCovered = baselineStarts.Length >= MinimumBaselineCoveredHours;
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accumulator = links.GetValueOrDefault(key);
            var finding = open.GetValueOrDefault(key);
            var recentHours = accumulator?.Active(baselineEnd, starts.Length) ?? 0;
            var baselineHours = accumulator?.Active(0, baselineEnd) ?? 0;
            var baselineDays = accumulator?.Days(0, baselineEnd, dayBits) ?? 0;
            var observed = accumulator?.LastObserved ?? Instant.MinValue;
            var baselinePersistent =
                baselineHours >= MinimumBaselineActiveHours
                && baselineDays >= MinimumBaselineActiveDays;
            // A finding keeps the baseline that confirmed it. When that baseline ages
            // out of the readable window, positive recent link evidence can still
            // recover it instead of leaving it open forever.
            var confirmedBaseline = baselinePersistent
                ? baselineHours
                : finding?.BaselineHours ?? 0;
            var relevant = RelevantObservers(key, directionListeners, endpointListeners);
            var observersRecent = ObserverCovered(relevant, observerHours, true);
            var observersBoth = ObserverCovered(relevant, observerHours, false);
            var activeBoth = activity.Contains(key.From) && activity.Contains(key.To);
            if (finding is null)
            {
                // Moderation, a quiet endpoint, missing observer summaries or a policy
                // mismatch must never open a finding, and neither may a link that was
                // never persistent.
                if (
                    !baselinePersistent
                    || !recentCovered
                    || !baselineCovered
                    || !observersBoth
                    || !activeBoth
                )
                {
                    continue;
                }
                var expected = baselineHours * RecentWindow.TotalHours / BaselineWindow.TotalHours;
                var low = recentHours <= expected * MaterialDropFraction;
                if (!low)
                {
                    continue;
                }
                database.LinkDeclineFindings.Add(
                    new LinkDeclineFinding
                    {
                        Id = GuidV7.Create(clock),
                        FromNodeId = key.From,
                        ToNodeId = key.To,
                        Evidence = key.Evidence,
                        Open = true,
                        DetectedAt = now,
                        CheckedAt = now,
                        From = from,
                        To = end,
                        BaselineFrom = baselineFrom,
                        LastObserved = observed,
                        RecentHours = recentHours,
                        BaselineHours = baselineHours,
                        RecentCoveredHours = recentStarts.Length,
                        BaselineCoveredHours = baselineStarts.Length,
                        MinimumHopPrefixBytes = hops.MinimumBytes,
                        CoverageUnknown = false,
                        Lost = recentHours == 0,
                    }
                );
                continue;
            }
            Refresh(
                finding,
                now,
                from,
                end,
                baselineFrom,
                recentHours,
                baselineHours,
                recentStarts.Length,
                baselineStarts.Length,
                baselinePersistent,
                observed
            );
            if (recentHours > 0)
            {
                finding.Lost = false;
            }
            if (confirmedBaseline == 0)
            {
                finding.CoverageUnknown = true;
                continue;
            }
            var usual = confirmedBaseline * RecentWindow.TotalHours / BaselineWindow.TotalHours;
            var dropped = recentHours <= usual * MaterialDropFraction;
            var healthy =
                recentHours >= MinimumHealthyHours && recentHours >= usual * HealthyFraction;
            // Recovery needs positive evidence in both directions of the link: recent
            // link hours, recent observer summaries and active endpoints. Silence is
            // never recovery, and the readable baseline may already have aged out.
            if (healthy && recentCovered && observersRecent && activeBoth)
            {
                finding.Open = null;
                finding.RecoveredAt = now;
                finding.CoverageUnknown = false;
                finding.Lost = false;
                continue;
            }
            var confirmed = recentCovered && observersRecent && activeBoth;
            if (confirmed)
            {
                // The lost marker only describes an empty recent day. Any returning
                // hour is a decline, never a continuing loss.
                finding.Lost = dropped && recentHours == 0;
                finding.CoverageUnknown = false;
            }
            else
            {
                finding.CoverageUnknown = true;
            }
        }
    }

    // Observer summaries are aggregated per observer in SQL. A completed global hour
    // alone cannot show that any listener was still feeding the summaries.
    private static async Task<Dictionary<Guid, ObserverHours>> ObserverHoursAsync(
        TrackingDbContext database,
        Instant[] starts,
        Instant recentFrom,
        CancellationToken cancellationToken
    )
    {
        if (starts.Length == 0)
        {
            return [];
        }
        var rows = await database
            .ObserverTrafficHours.AsNoTracking()
            .Where(row => starts.Contains(row.Start))
            .GroupBy(row => row.ObserverId)
            .Select(group => new ObserverHours(
                group.Key,
                group.Count(row => row.Start >= recentFrom),
                group.Count(row => row.Start < recentFrom)
            ))
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(row => row.ObserverId);
    }

    // Coverage requires a listener associated with this direction or an endpoint.
    private static bool ObserverCovered(
        HashSet<Guid>? relevant,
        Dictionary<Guid, ObserverHours> hours,
        bool recentOnly
    )
    {
        // Without a listener tied to an endpoint the summary window is simply unknown.
        // An unrelated global observer is not evidence for this link.
        if (relevant is not { Count: > 0 })
        {
            return false;
        }
        foreach (var observer in relevant)
        {
            if (
                hours.TryGetValue(observer, out var covered)
                && covered.Recent >= MinimumRecentCoveredHours
                && (recentOnly || covered.Baseline >= MinimumBaselineCoveredHours)
            )
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<Guid>? RelevantObservers(
        LinkKey key,
        Dictionary<LinkKey, HashSet<Guid>> directionListeners,
        Dictionary<Guid, HashSet<Guid>> endpointListeners
    )
    {
        if (directionListeners.TryGetValue(key, out var direct) && direct.Count > 0)
        {
            return direct;
        }
        var relevant = new HashSet<Guid>();
        if (endpointListeners.TryGetValue(key.From, out var from))
        {
            relevant.UnionWith(from);
        }
        if (endpointListeners.TryGetValue(key.To, out var to))
        {
            relevant.UnionWith(to);
        }
        return relevant.Count > 0 ? relevant : null;
    }

    private static void AddListener(
        Dictionary<Guid, HashSet<Guid>> listeners,
        Guid node,
        Guid observer
    )
    {
        if (!listeners.TryGetValue(node, out var found))
        {
            listeners[node] = found = [];
        }
        found.Add(observer);
    }

    // Positive endpoint activity means evidence inside the recent day. A stale-after
    // lifecycle only proves the last advert is recent enough to exist, so it cannot
    // stand in for traffic that is no longer being carried.
    private static async Task<HashSet<Guid>> ActivityAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        Instant[] recentStarts,
        CancellationToken cancellationToken
    )
    {
        var active = new HashSet<Guid>();
        if (nodeIds.Length == 0 || recentStarts.Length == 0)
        {
            return active;
        }
        active.UnionWith(
            await database
                .LinkTrafficHours.AsNoTracking()
                .Where(row => recentStarts.Contains(row.Start) && nodeIds.Contains(row.FromNodeId))
                .Select(row => row.FromNodeId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        active.UnionWith(
            await database
                .LinkTrafficHours.AsNoTracking()
                .Where(row =>
                    recentStarts.Contains(row.Start)
                    && row.ToNodeId != null
                    && nodeIds.Contains(row.ToNodeId.Value)
                )
                .Select(row => row.ToNodeId!.Value)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        active.UnionWith(
            await database
                .RelayTrafficHours.AsNoTracking()
                .Where(row =>
                    recentStarts.Contains(row.Start)
                    && nodeIds.Contains(row.NodeId)
                    && row.NonAdvertPayloads > 0
                )
                .Select(row => row.NodeId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        return active;
    }

    private static void Refresh(
        LinkDeclineFinding finding,
        Instant now,
        Instant from,
        Instant end,
        Instant baselineFrom,
        int recentHours,
        int baselineHours,
        int recentCoveredHours,
        int baselineCoveredHours,
        bool baselinePersistent,
        Instant observed
    )
    {
        finding.CheckedAt = now;
        if (observed != Instant.MinValue)
        {
            finding.LastObserved = observed;
        }
        finding.RecentCoveredHours = recentCoveredHours;
        // The recent comparison is always the current rolling day.
        finding.From = from;
        finding.To = end;
        finding.RecentHours = recentHours;
        // Keep the baseline that confirmed the occurrence when the readable window has
        // already aged out. Its start, active hours and covered hours stay together so
        // an old confirmed week is neither presented nor measured as the current one.
        if (baselinePersistent)
        {
            finding.BaselineFrom = baselineFrom;
            finding.BaselineHours = baselineHours;
            finding.BaselineCoveredHours = baselineCoveredHours;
        }
    }

    // The 192-hour window spans at most eight UTC dates, so a single day mask is
    // enough for the persistence check.
    private static ulong[] DayBits(Instant[] starts)
    {
        var dates = new List<LocalDate>();
        var bits = new ulong[starts.Length];
        for (var index = 0; index < starts.Length; index++)
        {
            var date = starts[index].InUtc().Date;
            var slot = dates.IndexOf(date);
            if (slot < 0)
            {
                slot = dates.Count;
                dates.Add(date);
            }
            bits[index] = 1UL << slot;
        }
        return bits;
    }

    private record LinkKey(Guid From, Guid To, LinkEvidenceKind Evidence);

    private record LinkRow(
        Guid FromNodeId,
        Guid? ToNodeId,
        Guid? ListenerId,
        LinkEvidenceKind Evidence,
        byte[]? FirstHopPrefix,
        Instant Start,
        long Receptions,
        Instant LastAt
    );

    private record ObserverHours(Guid ObserverId, int Recent, int Baseline);

    // One bit per covered hour keeps a direction's activity compact regardless of how
    // many rows contributed to it.
    private class Accumulator(int words)
    {
        private readonly ulong[] hours = new ulong[words];
        public Instant LastObserved { get; private set; } = Instant.MinValue;

        public void Include(int index, long receptions, Instant lastAt)
        {
            if (receptions > 0)
            {
                hours[index >> 6] |= 1UL << (index & 63);
            }
            LastObserved = Instant.Max(LastObserved, lastAt);
        }

        public int Active(int from, int to)
        {
            var count = 0;
            for (var index = from; index < to; index++)
            {
                if ((hours[index >> 6] & (1UL << (index & 63))) != 0)
                {
                    count++;
                }
            }
            return count;
        }

        public int Days(int from, int to, ulong[] dayBits)
        {
            var mask = 0UL;
            for (var index = from; index < to; index++)
            {
                if ((hours[index >> 6] & (1UL << (index & 63))) != 0)
                {
                    mask |= dayBits[index];
                }
            }
            return BitOperations.PopCount(mask);
        }
    }
}
