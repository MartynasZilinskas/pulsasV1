using System.Collections.Immutable;
using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Analytics.IObserverReportManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

// Compares the last status and packet arrivals with each observer's own recorded
// cadence. The status arrival and interval come from ingestion, so the detector
// never trusts the publisher clock and never needs a measurement row.
public class ObserverReportManager(IDbContextFactory<TrackingDbContext> databases, IClock clock)
    : IObserverReportManager
{
    // A feed that reports more often than this is still judged against this floor,
    // so a few fast heartbeats cannot make an ordinary pause look like an outage.
    private const long MinimumDetectionSeconds = 60;

    // Arrival evidence is bounded: the newest arrivals describe the current cadence.
    private const int RecentArrivalLimit = 64;

    // A publisher timestamp is a claim. Allow a small clock difference before a
    // status is treated as late.
    private static readonly Duration Tolerance = Duration.FromSeconds(30);

    // Traffic is bursty, so a quiet feed needs a wide margin before it counts as gone.
    private const int SilenceFactor = 3;
    private static readonly Duration MinimumPacketSilence = Duration.FromMinutes(10);

    // Silent feeds that stopped within this window cannot be separated from one
    // shared ingestion interruption. Unrelated older gaps stay independent.
    private static readonly Duration SharedStopWindow = Duration.FromMinutes(10);

    public async Task CheckAsync(Check input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = input.Now;
        // Delivery and maintenance create one context per unit of work. A check is
        // one unit of work and must not share change tracking with either.
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
        // Moderation removes the identity from statistical participation. Observers
        // that only ever supplied packets are included so a shared silence is not
        // misread as one observer's outage.
        var observers = await database
            .Observers.AsNoTracking()
            .Where(row =>
                !database.IdentityPolicies.Any(policy => policy.PublicKey == row.PublicKey)
            )
            .OrderBy(row => row.Id)
            .Select(row => new Snapshot(
                row.Id,
                row.LastStatusAt,
                row.LastStatusArrival,
                row.StatusIntervalSeconds,
                row.LastStatusGapSeconds,
                row.StatusRegionCode
            ))
            .ToArrayAsync(cancellationToken);
        var open = await database
            .ObserverReportFindings.Where(finding => finding.Open == true)
            .ToDictionaryAsync(finding => finding.ObserverId, cancellationToken);
        // Packet evidence is needed for a late or unmeasured status feed, and for an
        // observer that never reported status.
        var judged = observers
            .Where(observer =>
                observer.LastStatusAt is null
                || observer.StatusIntervalSeconds is null
                || observer.LastStatusArrival is null
                || IsStale(
                    now,
                    observer.LastStatusArrival.Value,
                    observer.StatusIntervalSeconds.Value
                )
            )
            .Select(observer => observer.Id)
            .ToArray();
        var arrivals = await PacketArrivalsAsync(database, judged, now, cancellationToken);
        var analyses = new List<Analysis>(observers.Length);
        foreach (var observer in observers)
        {
            var finding = open.GetValueOrDefault(observer.Id);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var packets = arrivals.GetValueOrDefault(observer.Id) ?? [];
            analyses.Add(
                input.IngestionFailed
                    ? Failure(observer, finding, packets, input)
                    : Classify(observer, finding, packets, now)
            );
        }
        // Several feeds that stop in the same moment cannot be separated into
        // independent outages and a shared ingestion failure.
        var silent = analyses
            .Where(analysis => analysis.Kind is Outcome.FeedMissing or Outcome.PacketSilent)
            .ToArray();
        var shared = SharedSilences(silent);
        // An occurrence that ended between checks releases its open marker before the
        // next occurrence is inserted, so the unique index never sees two open rows.
        var reopen = new List<Analysis>();
        foreach (var analysis in analyses)
        {
            Apply(database, analysis, shared.Contains(analysis.Observer.Id), now, reopen);
        }
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            if (reopen.Count > 0)
            {
                foreach (var analysis in reopen)
                {
                    var (assessment, severity) = Problem(
                        analysis,
                        shared.Contains(analysis.Observer.Id)
                    );
                    database.ObserverReportFindings.Add(
                        Occurrence(analysis, now, assessment, severity)
                    );
                }
                await database.SaveChangesAsync(cancellationToken);
            }
        }
        catch (DbUpdateException exception) when (ExpectedConflict(exception))
        {
            // A concurrent check or an identity deletion won this row. Its state is
            // authoritative; the next check reads it again instead of merging evidence.
            return;
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static Analysis Classify(
        Snapshot observer,
        ObserverReportFinding? finding,
        PacketArrival[] packets,
        Instant now
    )
    {
        var packetCadence = ExpectedSeconds(packets);
        // A confirmed ingestion failure outlives reconnection. Only fresh evidence
        // can close it; a later unrelated gap must not replace it.
        if (finding?.Assessment is ObserverReportAssessment.IngestionFailure)
        {
            if (
                observer.StatusIntervalSeconds is { } interval
                && observer.LastStatusArrival is { } arrival
                && !IsStale(now, arrival, interval)
            )
            {
                return Fresh(observer, finding, packets, arrival, interval, packetCadence);
            }
            // Packets that arrive after the detection prove the path carries this
            // observer's traffic again, with or without the failed Worker still
            // reporting. The occurrence stays open only for the late status feed.
            if (
                packetCadence is { } cadence
                && !IsSilent(now, packets, cadence)
                && LastPacket(packets) is { } last
                && last > finding.DetectedAt
            )
            {
                return
                    observer.StatusIntervalSeconds is { } statusSeconds
                    && observer.LastStatusArrival is not null
                    ? new(
                        observer,
                        finding,
                        Outcome.StatusMissing,
                        Regions(observer, packets),
                        observer.LastStatusArrival,
                        last,
                        statusSeconds,
                        cadence
                    )
                    : Packets(observer, finding, packets, cadence, Outcome.FreshPackets);
            }
            return new(
                observer,
                finding,
                Outcome.IngestionFailure,
                Regions(observer, packets),
                observer.LastStatusArrival,
                LastPacket(packets),
                observer.StatusIntervalSeconds,
                packetCadence,
                // A packet-only occurrence can still show its own recovery pair.
                PacketRecovery: packetCadence is { } pair ? PacketRecovery(packets, pair) : null
            );
        }
        if (
            observer.StatusIntervalSeconds is not { } expectedStatus
            || observer.LastStatusArrival is not { } lastArrival
        )
        {
            // A migrated or one-report observer has no status cadence yet. Its packet
            // baseline still shows whether the feed stopped, and packets recover it.
            return packetCadence is { } cadence
                ? Packets(
                    observer,
                    finding,
                    packets,
                    cadence,
                    IsSilent(now, packets, cadence) ? Outcome.PacketSilent : Outcome.FreshPackets
                )
                : new(observer, finding, Outcome.Insufficient, [], null, null, null, null);
        }
        if (!IsStale(now, lastArrival, expectedStatus))
        {
            return Fresh(observer, finding, packets, lastArrival, expectedStatus, packetCadence);
        }
        var regions = Regions(observer, packets);
        var kind = packetCadence switch
        {
            // Continued traffic means the observer still reports, so only its status
            // feed is late. Packet silence means the feed itself stopped.
            { } cadence when !IsSilent(now, packets, cadence) => Outcome.StatusMissing,
            { } => Outcome.FeedMissing,
            null => Outcome.Uncertain,
        };
        return new(
            observer,
            finding,
            kind,
            regions,
            lastArrival,
            LastPacket(packets),
            expectedStatus,
            packetCadence
        );
    }

    // A failed ingestion path explains only a feed that stopped when the failure
    // began, in a served region, and not one whose packets kept arriving. Anything
    // else keeps its own evidence, and a confirmed failure survives reconnection.
    private static Analysis Failure(
        Snapshot observer,
        ObserverReportFinding? finding,
        PacketArrival[] packets,
        Check input
    )
    {
        if (finding?.Assessment is ObserverReportAssessment.IngestionFailure)
        {
            // A still-failing path keeps a silent feed's attribution, while fresh
            // status or resumed packets end it in Classify.
            return Classify(observer, finding, packets, input.Now);
        }
        var regions = Affected(Regions(observer, packets), input.ReceivingRegions);
        if (regions.Length == 0)
        {
            return Classify(observer, finding, packets, input.Now);
        }
        var packetCadence = ExpectedSeconds(packets);
        var packetSilent = packetCadence is { } interval && IsSilent(input.Now, packets, interval);
        if (
            observer.StatusIntervalSeconds is not { } expectedStatus
            || observer.LastStatusArrival is not { } lastArrival
        )
        {
            if (
                packetCadence is not { } cadence
                || !packetSilent
                || !Coincides(input.IngestionFailedSince, LastPacket(packets), cadence)
            )
            {
                return Classify(observer, finding, packets, input.Now);
            }
            return new(
                observer,
                finding,
                Outcome.IngestionFailure,
                regions,
                null,
                LastPacket(packets),
                null,
                cadence,
                PacketRecovery: PacketRecovery(packets, cadence)
            );
        }
        if (!IsStale(input.Now, lastArrival, expectedStatus))
        {
            return Classify(observer, finding, packets, input.Now);
        }
        // Continued packets prove the observer is still reporting, so an ingestion
        // failure cannot explain a status-only gap.
        if (packetCadence is { } continued && !IsSilent(input.Now, packets, continued))
        {
            return Classify(observer, finding, packets, input.Now);
        }
        if (
            !Coincides(
                input.IngestionFailedSince,
                Later(lastArrival, LastPacket(packets)),
                expectedStatus
            )
        )
        {
            return Classify(observer, finding, packets, input.Now);
        }
        return new(
            observer,
            finding,
            Outcome.IngestionFailure,
            regions,
            lastArrival,
            LastPacket(packets),
            expectedStatus,
            packetCadence
        );
    }

    private static Analysis Fresh(
        Snapshot observer,
        ObserverReportFinding? finding,
        PacketArrival[] packets,
        Instant arrival,
        long expectedStatus,
        long? packetCadence
    ) =>
        new(
            observer,
            finding,
            Outcome.Fresh,
            [],
            arrival,
            LastPacket(packets),
            expectedStatus,
            packetCadence,
            StatusRecovery: StatusRecovery(
                arrival,
                observer.LastStatusGapSeconds,
                // The occurrence compares recovery against the cadence recorded at
                // detection, not one an outage pair may have inflated since.
                finding?.ExpectedStatusSeconds
                    ?? expectedStatus
            )
        );

    private static Analysis Packets(
        Snapshot observer,
        ObserverReportFinding? finding,
        PacketArrival[] packets,
        long cadence,
        Outcome kind
    ) =>
        new(
            observer,
            finding,
            kind,
            Regions(observer, packets),
            null,
            LastPacket(packets),
            null,
            cadence,
            PacketRecovery: PacketRecovery(packets, cadence)
        );

    private void Apply(
        TrackingDbContext database,
        Analysis analysis,
        bool shared,
        Instant now,
        List<Analysis> reopen
    )
    {
        var finding = analysis.Finding;
        if (analysis.Kind is Outcome.Fresh)
        {
            if (finding is null)
            {
                return;
            }
            finding.CheckedAt = now;
            Confirm(finding, now, analysis.StatusRecovery, status: true);
            if (analysis.LastPacketArrival is { } packet)
            {
                finding.LastPacketArrival = Later(finding.LastPacketArrival, packet);
            }
            return;
        }
        if (analysis.Kind is Outcome.FreshPackets)
        {
            if (finding is null)
            {
                return;
            }
            finding.CheckedAt = now;
            Confirm(finding, now, analysis.PacketRecovery, status: false);
            return;
        }
        if (analysis.Kind is Outcome.Insufficient)
        {
            if (finding is not null)
            {
                finding.CheckedAt = now;
            }
            return;
        }
        var (assessment, severity) = Problem(analysis, shared);
        if (finding is null)
        {
            database.ObserverReportFindings.Add(Occurrence(analysis, now, assessment, severity));
            return;
        }
        // The earlier occurrence may have ended between checks and the feed may then
        // have stopped again. The close is confirmed here and the new occurrence is
        // inserted once this row has released the unique open marker.
        if (
            Recovery(analysis, finding) is { } evidence
            && Confirm(finding, now, evidence, analysis.LastStatusArrival is not null)
        )
        {
            finding.CheckedAt = now;
            reopen.Add(analysis);
            return;
        }
        if (analysis.Regions.Length > 0)
        {
            finding.RegionCodes = analysis.Regions;
        }
        finding.Assessment = assessment;
        finding.Severity = severity;
        finding.CheckedAt = now;
        finding.LastStatusArrival = Later(finding.LastStatusArrival, analysis.LastStatusArrival);
        finding.LastPacketArrival = Later(finding.LastPacketArrival, analysis.LastPacketArrival);
        finding.ExpectedStatusSeconds = analysis.ExpectedStatusSeconds
            ?? finding.ExpectedStatusSeconds;
        finding.ExpectedPacketSeconds = analysis.ExpectedPacketSeconds
            ?? finding.ExpectedPacketSeconds;
    }

    private static (ObserverReportAssessment Assessment, NetworkHealthSeverity Severity) Problem(
        Analysis analysis,
        bool shared
    )
    {
        var assessment = analysis.Kind switch
        {
            Outcome.StatusMissing => ObserverReportAssessment.StatusMissing,
            Outcome.FeedMissing or Outcome.PacketSilent when !shared =>
                ObserverReportAssessment.FeedMissing,
            Outcome.IngestionFailure => ObserverReportAssessment.IngestionFailure,
            _ => ObserverReportAssessment.CoverageUncertain,
        };
        return (
            assessment,
            assessment is ObserverReportAssessment.CoverageUncertain
                ? NetworkHealthSeverity.Observation
                : NetworkHealthSeverity.Warning
        );
    }

    private ObserverReportFinding Occurrence(
        Analysis analysis,
        Instant now,
        ObserverReportAssessment assessment,
        NetworkHealthSeverity severity
    ) =>
        new()
        {
            Id = GuidV7.Create(clock),
            ObserverId = analysis.Observer.Id,
            RegionCodes = analysis.Regions,
            Assessment = assessment,
            Severity = severity,
            DetectedAt = now,
            CheckedAt = now,
            LastStatusArrival = analysis.LastStatusArrival,
            LastPacketArrival = analysis.LastPacketArrival,
            ExpectedStatusSeconds = analysis.ExpectedStatusSeconds,
            ExpectedPacketSeconds = analysis.ExpectedPacketSeconds,
            Open = true,
        };

    // The evidence that ends an earlier occurrence even though the feed is still
    // unwell now: its newest status gap, or the packet pair kept by a packet-only
    // analysis. Old evidence never closes anything because Confirm requires both
    // arrivals to follow the detection.
    private static RecoveryEvidence? Recovery(Analysis analysis, ObserverReportFinding finding)
    {
        if (
            analysis.LastStatusArrival is { } latest
            && analysis.Observer.LastStatusGapSeconds is { } gap
            && (finding.ExpectedStatusSeconds ?? analysis.ExpectedStatusSeconds) is { } expected
        )
        {
            return StatusRecovery(latest, gap, expected);
        }
        return analysis.PacketRecovery;
    }

    // Two timely arrivals after the detection confirm a recovery. The pair comes from
    // the recorded status gap or the two newest packet arrivals, so a single check may
    // close while repeated checks with the same evidence never can.
    private static bool Confirm(
        ObserverReportFinding finding,
        Instant now,
        RecoveryEvidence? recovery,
        bool status
    )
    {
        if (recovery is not { } evidence)
        {
            return false;
        }
        var previous = status ? finding.LastStatusArrival : finding.LastPacketArrival;
        if (previous is { } seen && evidence.Latest <= seen)
        {
            return false;
        }
        if (status)
        {
            finding.LastStatusArrival = evidence.Latest;
        }
        else
        {
            finding.LastPacketArrival = evidence.Latest;
        }
        if (
            evidence.Timely
            && evidence.Latest > finding.DetectedAt
            && evidence.Previous > finding.DetectedAt
        )
        {
            finding.Open = null;
            finding.RecoveredAt = now;
            return true;
        }
        return false;
    }

    // One bounded set of the newest arrivals per observer, so the check does not run
    // a query per observer.
    private static async Task<Dictionary<Guid, PacketArrival[]>> PacketArrivalsAsync(
        TrackingDbContext database,
        Guid[] observerIds,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        if (observerIds.Length == 0)
        {
            return [];
        }
        // Project the outer observer into the taken row so EF keeps a correlated
        // lateral join instead of numbering every retained reception.
        var rows = await database
            .Observers.Where(row => observerIds.Contains(row.Id))
            .SelectMany(observer =>
                database
                    .EligibleReceptions.Where(reception =>
                        reception.ObserverId == observer.Id && reception.ArrivedAt <= now
                    )
                    .OrderByDescending(reception => reception.ArrivedAt)
                    .Take(RecentArrivalLimit)
                    .Select(reception => new PacketArrival(
                        observer.Id,
                        reception.ArrivedAt,
                        reception.RegionCode
                    ))
            )
            .ToArrayAsync(cancellationToken);
        return rows.GroupBy(row => row.ObserverId)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(row => row.ArrivedAt).ToArray()
            );
    }

    // The status region and the regions that actually delivered packets all describe
    // where the observer was last seen. The list is bounded by distinct regions in the
    // recent arrivals, not an arbitrary cap.
    private static string[] Regions(Snapshot observer, PacketArrival[] arrivals)
    {
        var regions = new List<string>();
        if (observer.RegionCode is { } status)
        {
            regions.Add(status);
        }
        foreach (var arrival in arrivals)
        {
            if (!regions.Contains(arrival.RegionCode, StringComparer.Ordinal))
            {
                regions.Add(arrival.RegionCode);
            }
        }
        return [.. regions];
    }

    private static string[] Affected(string[] actual, ImmutableArray<string> receiving)
    {
        if (receiving.IsDefaultOrEmpty)
        {
            return actual;
        }
        var affected = actual.Where(receiving.Contains).Distinct(StringComparer.Ordinal).ToArray();
        return affected;
    }

    private static Instant? LastPacket(PacketArrival[] arrivals) =>
        arrivals.Length > 0 ? arrivals[0].ArrivedAt : null;

    private static List<Instant> DistinctInstants(PacketArrival[] arrivals)
    {
        var distinct = new List<Instant>(arrivals.Length);
        foreach (var arrival in arrivals)
        {
            if (distinct.Count == 0 || distinct[^1] != arrival.ArrivedAt)
            {
                distinct.Add(arrival.ArrivedAt);
            }
        }
        return distinct;
    }

    // The median gap ignores one outage, and the actual interval is stored rather than
    // replaced with a detection floor. Four distinct arrivals leave the smallest
    // sample that survives one outage gap.
    private static long? ExpectedSeconds(PacketArrival[] arrivals)
    {
        var distinct = DistinctInstants(arrivals);
        if (distinct.Count <= 3)
        {
            return null;
        }
        var gaps = new long[distinct.Count - 1];
        for (var index = 1; index < distinct.Count; index++)
        {
            gaps[index - 1] =
                distinct[index - 1].ToUnixTimeTicks() - distinct[index].ToUnixTimeTicks();
        }
        Array.Sort(gaps);
        var middle = gaps.Length / 2;
        var median = gaps.Length % 2 == 1 ? gaps[middle] : (gaps[middle - 1] + gaps[middle]) / 2;
        return Math.Max(1, median / NodaConstants.TicksPerSecond);
    }

    // The newest status gap, or the two newest distinct packet arrivals, form the
    // recovery pair. A gap much wider than the usual cadence is another outage, not
    // two confirmations.
    private static RecoveryEvidence? StatusRecovery(
        Instant latest,
        long? gapSeconds,
        long? expectedSeconds
    )
    {
        if (gapSeconds is not { } gap || gap <= 0 || expectedSeconds is not { } expected)
        {
            return null;
        }
        var width = Duration.FromSeconds(gap);
        return new(
            latest,
            latest - width,
            width <= Duration.FromSeconds(expected) * SilenceFactor + Tolerance
        );
    }

    private static RecoveryEvidence? PacketRecovery(PacketArrival[] arrivals, long expectedSeconds)
    {
        var distinct = DistinctInstants(arrivals);
        if (distinct.Count < 2)
        {
            return null;
        }
        var width = distinct[0] - distinct[1];
        return new(
            distinct[0],
            distinct[1],
            width <= Duration.FromSeconds(expectedSeconds) * SilenceFactor + Tolerance
        );
    }

    // The failure onset must sit inside the feed's usual reporting window. A gap that
    // began much earlier belongs to the feed, not to the failed path.
    private static bool Coincides(Instant? failedSince, Instant? stopped, long expectedSeconds)
    {
        if (failedSince is not { } onset || stopped is not { } stop)
        {
            return true;
        }
        var window = Duration.FromSeconds(expectedSeconds) * SilenceFactor + Tolerance;
        return stop >= onset - window && stop <= onset + window;
    }

    internal static bool IsStale(Instant now, Instant lastArrival, long interval) =>
        now - lastArrival
        > Duration.FromSeconds(Math.Max(interval, MinimumDetectionSeconds)) + Tolerance;

    private static bool IsSilent(Instant now, PacketArrival[] arrivals, long interval) =>
        arrivals.Length == 0
        || (
            now - arrivals[0].ArrivedAt > Duration.FromSeconds(interval) * SilenceFactor
            && now - arrivals[0].ArrivedAt > MinimumPacketSilence
        );

    // Silent stops are sorted once; only adjacent stops inside the window share one
    // attribution.
    private static HashSet<Guid> SharedSilences(Analysis[] silent)
    {
        var stopped = silent
            .Where(analysis => analysis.LastPacketArrival is not null)
            .OrderBy(analysis => analysis.LastPacketArrival)
            .ToArray();
        var shared = new HashSet<Guid>();
        for (var index = 1; index < stopped.Length; index++)
        {
            if (
                stopped[index].LastPacketArrival!.Value
                    - stopped[index - 1].LastPacketArrival!.Value
                <= SharedStopWindow
            )
            {
                shared.Add(stopped[index - 1].Observer.Id);
                shared.Add(stopped[index].Observer.Id);
            }
        }
        return shared;
    }

    private static Instant? Later(Instant? left, Instant? right) =>
        left is { } first && (right is not { } second || first >= second) ? first : right;

    private static bool ExpectedConflict(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || PostgresWriteErrors.ObserverReportConflict(exception);

    private enum Outcome
    {
        Fresh,
        FreshPackets,
        PacketSilent,
        StatusMissing,
        FeedMissing,
        Uncertain,
        IngestionFailure,
        Insufficient,
    }

    private record Snapshot(
        Guid Id,
        Instant? LastStatusAt,
        Instant? LastStatusArrival,
        long? StatusIntervalSeconds,
        long? LastStatusGapSeconds,
        string? RegionCode
    );

    private record PacketArrival(Guid ObserverId, Instant ArrivedAt, string RegionCode);

    private record RecoveryEvidence(Instant Latest, Instant Previous, bool Timely);

    private record Analysis(
        Snapshot Observer,
        ObserverReportFinding? Finding,
        Outcome Kind,
        string[] Regions,
        Instant? LastStatusArrival,
        Instant? LastPacketArrival,
        long? ExpectedStatusSeconds,
        long? ExpectedPacketSeconds,
        RecoveryEvidence? StatusRecovery = null,
        RecoveryEvidence? PacketRecovery = null
    );
}
