using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Analytics;

// Compares the last two complete hours of an observer's receptions with the same
// clock hours on the previous seven days. Nearby observers that habitually hear the
// same flood payloads must still hear that traffic, otherwise the region is quiet and
// no receiver fault is claimed. Only stored hourly aggregates and short-lived raw
// overlap evidence are read; a missing or incomplete hour is never treated as zero.
public class ObserverReceptionManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HistoryRetention retention
) : IObserverReceptionManager
{
    private static readonly Duration Width = Duration.FromHours(1);

    // Seven days of the same two clock hours, with at least three usable days.
    private const int BaselineWindowDays = 7;
    private const int MinimumBaselineDays = 3;

    // Volume is only judged when the observer normally hears enough traffic, and a
    // drop must hold in both hours. Recovery needs both hours near the usual volume.
    private const long MinimumBaselineHourReceptions = 5;
    private const double MaterialDropFraction = 0.25;
    private const double HealthyFraction = 0.5;

    // Overlap is habitual when a peer shared this many distinct flood payloads.
    // The sample bounds the identifiers carried into the peer queries.
    private const int MinimumSharedPayloads = 3;
    private const int PayloadSampleLimit = 500;
    private const long MinimumPeerReceptions = 2;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var from = end - Width * 2;
        var currentStarts = new[] { from, end - Width };

        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);

        // Moderation removes an identity from statistical participation. Its stored
        // occurrence is left untouched, as are observers whose status has stopped.
        var observers = await database
            .Observers.AsNoTracking()
            .Where(row =>
                !database.IdentityPolicies.Any(policy => policy.PublicKey == row.PublicKey)
            )
            .OrderBy(row => row.Id)
            .Select(row => new Snapshot(
                row.Id,
                row.PublicKey,
                row.LastStatusArrival,
                row.StatusIntervalSeconds
            ))
            .ToArrayAsync(cancellationToken);
        var open = await database
            .ObserverReceptionFindings.Where(finding => finding.Open == true)
            .ToDictionaryAsync(finding => finding.ObserverId, cancellationToken);
        // Only the dropped observer needs fresh status, judged by the same staleness
        // rule as the missing-report check so the two never disagree. Peers still
        // count from their receptions alone, so they need no status feed.
        var fresh = observers
            .Where(observer =>
                observer.LastStatusArrival is { } arrival
                && observer.StatusIntervalSeconds is { } interval
                && !ObserverReportManager.IsStale(now, arrival, interval)
            )
            .ToArray();
        // An hour only gets a TrafficHour when it has processed receptions. Empty or
        // still unprocessed hours must not be read as measured zero, so an open
        // finding becomes uncertain instead of staying a confirmed warning.
        if (!await CompleteAsync(database, currentStarts, cancellationToken))
        {
            MarkUnavailable(open, fresh, now);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        // Peer overlap needs the raw receptions, which expire with the detail window.
        // Days whose hours were pruned or are already outside it are not usable.
        var evidenceFrom = now - retention.Detail;
        var days = new List<BaselineDay>();
        for (var offset = 1; offset <= BaselineWindowDays; offset++)
        {
            var first = from - Duration.FromDays(offset);
            if (first < evidenceFrom)
            {
                continue;
            }
            days.Add(new(first, first + Width));
        }
        var dayStarts = days.SelectMany(day => new[] { day.First, day.Second }).ToArray();
        var completeDays = await CompleteStartsAsync(database, dayStarts, cancellationToken);
        var pruned = await database
            .TrafficPruningHours.Where(hour => dayStarts.Contains(hour.Start))
            .Select(hour => hour.Start)
            .ToArrayAsync(cancellationToken);
        var usable = days.Where(day =>
                completeDays.Contains(day.First)
                && completeDays.Contains(day.Second)
                && !pruned.Contains(day.First)
                && !pruned.Contains(day.Second)
            )
            .ToArray();
        if (usable.Length < MinimumBaselineDays)
        {
            MarkUnavailable(open, fresh, now);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var usableStarts = usable
            .SelectMany(day => new[] { day.First, day.Second })
            .Distinct()
            .ToArray();
        var readStarts = usableStarts.Concat(currentStarts).ToArray();
        var stored = await database
            .ObserverTrafficHours.AsNoTracking()
            .Where(row => readStarts.Contains(row.Start))
            .Select(row => new StoredHour(row.ObserverId, row.Start, row.Totals))
            .ToArrayAsync(cancellationToken);
        var hours = new Dictionary<(Guid ObserverId, Instant Start), HourTotals?>();
        foreach (var row in stored)
        {
            // A correction may replace a row while its totals are unreadable. That hour
            // is unknown for this observer, not an empty one.
            hours[(row.ObserverId, row.Start)] = TryReadTotals(row.Totals);
        }
        var evaluations = new List<Evaluation>(fresh.Length);
        foreach (var observer in fresh)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = open.GetValueOrDefault(observer.Id);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var evaluation = Evaluate(observer, hours, usable, currentStarts, from, end);
            if (evaluation is not null)
            {
                evaluations.Add(evaluation);
            }
        }
        // Peer evidence is gathered once for every dropped observer, not once per
        // candidate and peer pair.
        var dropped = evaluations
            .Where(evaluation => evaluation.Status is Status.Insufficient)
            .Select(evaluation => evaluation.ObserverId)
            .ToArray();
        var peers =
            dropped.Length > 0
                ? await PeerEvidenceAsync(
                    database,
                    dropped,
                    usableStarts,
                    from,
                    end,
                    cancellationToken
                )
                : [];
        var resolved = new List<Evaluation>(evaluations.Count);
        foreach (var evaluation in evaluations)
        {
            var outcome = evaluation;
            if (evaluation.Status is Status.Insufficient)
            {
                var (peerCount, peerReceptions) = peers.GetValueOrDefault(evaluation.ObserverId);
                outcome = evaluation with
                {
                    Status =
                        peerCount > 0 && peerReceptions >= MinimumPeerReceptions
                            ? Status.Fault
                            : Status.Insufficient,
                    PeerCount = peerCount,
                    PeerReceptions = peerReceptions,
                };
            }
            resolved.Add(outcome);
        }
        // One batched read covers every finding that records a noise floor, instead
        // of one read per observer.
        var needed = resolved
            .Where(evaluation =>
                (evaluation.Status is Status.Fault or Status.Insufficient)
                || (
                    open.ContainsKey(evaluation.ObserverId)
                    && (evaluation.Status is Status.Stable or Status.Recovered)
                )
            )
            .Select(evaluation => evaluation.ObserverId)
            .ToHashSet();
        var floors =
            needed.Count > 0
                ? await NoiseFloorsAsync(
                    database,
                    observers.Where(observer => needed.Contains(observer.Id)).ToArray(),
                    from,
                    end,
                    cancellationToken
                )
                : [];
        foreach (var evaluation in resolved)
        {
            var result = floors.TryGetValue(evaluation.ObserverId, out var noiseFloor)
                ? evaluation with
                {
                    NoiseFloor = noiseFloor,
                }
                : evaluation;
            Apply(database, result, open.GetValueOrDefault(result.ObserverId), now);
        }
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static Evaluation? Evaluate(
        Snapshot observer,
        Dictionary<(Guid ObserverId, Instant Start), HourTotals?> hours,
        BaselineDay[] usable,
        Instant[] currentStarts,
        Instant from,
        Instant to
    )
    {
        if (!TryCurrent(hours, observer.Id, currentStarts, out var current))
        {
            return null;
        }
        double first = 0;
        double second = 0;
        var days = 0;
        foreach (var day in usable)
        {
            // A baseline day only counts when the observer itself has an hour in both
            // windows. Days from before the observer existed are not coverage of its
            // normal volume, however complete the region-wide hours are.
            if (
                !hours.ContainsKey((observer.Id, day.First))
                || !hours.ContainsKey((observer.Id, day.Second))
            )
            {
                continue;
            }
            if (
                !TryHour(hours, observer.Id, day.First, out var earlier)
                || !TryHour(hours, observer.Id, day.Second, out var later)
            )
            {
                continue;
            }
            first += earlier.Receptions;
            second += later.Receptions;
            days++;
        }
        var baselineFrom = usable.Min(day => day.First);
        var baselineTo = usable.Max(day => day.Second) + Width;
        var evidence = new Evidence(
            from,
            to,
            baselineFrom,
            baselineTo,
            days,
            current.EarlierReceptions + current.LaterReceptions,
            current.MinimumRssi,
            current.MaximumRssi
        );
        if (days < MinimumBaselineDays)
        {
            return new(observer.Id, Status.NoBaseline, evidence, 0, 0, 0, null);
        }
        var expectedFirst = first / days;
        var expectedSecond = second / days;
        if (
            expectedFirst < MinimumBaselineHourReceptions
            || expectedSecond < MinimumBaselineHourReceptions
        )
        {
            return new(observer.Id, Status.NoBaseline, evidence, 0, 0, 0, null);
        }
        var expected = (long)Math.Round(expectedFirst + expectedSecond);
        var low =
            current.EarlierReceptions <= expectedFirst * MaterialDropFraction
            && current.LaterReceptions <= expectedSecond * MaterialDropFraction;
        var healthy =
            current.EarlierReceptions >= expectedFirst * HealthyFraction
            && current.LaterReceptions >= expectedSecond * HealthyFraction;
        if (!low)
        {
            return new(
                observer.Id,
                healthy ? Status.Recovered : Status.Stable,
                evidence,
                expected,
                0,
                0,
                null
            );
        }
        // The peer and noise-floor reads run once for all dropped observers after
        // classification.
        return new(observer.Id, Status.Insufficient, evidence, expected, 0, 0, null);
    }

    private void Apply(
        TrackingDbContext database,
        Evaluation evaluation,
        ObserverReceptionFinding? finding,
        Instant now
    )
    {
        if (evaluation.Status is Status.NoBaseline)
        {
            if (finding is null)
            {
                return;
            }
            // Without a comparison the last confirmed state stays open and becomes
            // uncertain; missing history is not evidence of recovery.
            finding.CheckedAt = now;
            finding.InsufficientEvidence = true;
            return;
        }
        if (finding is null)
        {
            // A drop with a quiet region is still an occurrence: the operator must see
            // that the receiver cannot be assessed, not only learn it after a prior fault.
            if (evaluation.Status is not (Status.Fault or Status.Insufficient))
            {
                return;
            }
            database.ObserverReceptionFindings.Add(
                new ObserverReceptionFinding
                {
                    Id = GuidV7.Create(clock),
                    ObserverId = evaluation.ObserverId,
                    Open = true,
                    DetectedAt = now,
                    CheckedAt = now,
                    From = evaluation.From,
                    To = evaluation.To,
                    BaselineFrom = evaluation.BaselineFrom,
                    BaselineTo = evaluation.BaselineTo,
                    Receptions = evaluation.Receptions,
                    ExpectedReceptions = evaluation.ExpectedReceptions,
                    PeerReceptions = evaluation.PeerReceptions,
                    BaselineDays = evaluation.BaselineDays,
                    PeerCount = evaluation.PeerCount,
                    NoiseFloor = evaluation.NoiseFloor,
                    MinimumRssi = evaluation.MinimumRssi,
                    MaximumRssi = evaluation.MaximumRssi,
                    InsufficientEvidence = evaluation.Status is Status.Insufficient,
                }
            );
            return;
        }
        Update(finding, evaluation, now);
        if (evaluation.Status is Status.Recovered)
        {
            // Two healthy hours confirm the receiver hears its usual traffic again.
            finding.Open = null;
            finding.RecoveredAt = now;
        }
    }

    private static void Update(ObserverReceptionFinding finding, Evaluation evaluation, Instant now)
    {
        finding.CheckedAt = now;
        finding.From = evaluation.From;
        finding.To = evaluation.To;
        finding.BaselineFrom = evaluation.BaselineFrom;
        finding.BaselineTo = evaluation.BaselineTo;
        finding.Receptions = evaluation.Receptions;
        finding.ExpectedReceptions = evaluation.ExpectedReceptions;
        finding.PeerReceptions = evaluation.PeerReceptions;
        finding.BaselineDays = evaluation.BaselineDays;
        finding.PeerCount = evaluation.PeerCount;
        finding.NoiseFloor = evaluation.NoiseFloor;
        finding.MinimumRssi = evaluation.MinimumRssi;
        finding.MaximumRssi = evaluation.MaximumRssi;
        // A still-quiet region stays uncertain until peer evidence confirms a fault
        // or two healthy hours close the occurrence. Ordinary volume alone neither
        // clears the uncertainty nor turns it into a warning.
        finding.InsufficientEvidence =
            evaluation.Status is Status.Insufficient
            || (finding.InsufficientEvidence && evaluation.Status is Status.Stable);
    }

    private static void MarkUnavailable(
        Dictionary<Guid, ObserverReceptionFinding> open,
        Snapshot[] fresh,
        Instant now
    )
    {
        foreach (var observer in fresh)
        {
            if (open.GetValueOrDefault(observer.Id) is { } finding && finding.CheckedAt <= now)
            {
                finding.CheckedAt = now;
                finding.InsufficientEvidence = true;
            }
        }
    }

    // Batched for all dropped observers. Historical co-hearing decides who the
    // habitual peers are; their current activity is any fresh flood, including
    // payloads the observer never heard before. Time-range predicates keep every
    // query on the arrival index, and each candidate's payload sample is capped in
    // SQL rather than after materialization.
    private static async Task<Dictionary<Guid, (int Count, long Receptions)>> PeerEvidenceAsync(
        TrackingDbContext database,
        Guid[] candidates,
        Instant[] usableStarts,
        Instant from,
        Instant to,
        CancellationToken cancellationToken
    )
    {
        var baselineFrom = usableStarts.Min();
        var baselineTo = usableStarts.Max() + Width;
        // A global limit would let one busy observer consume every other observer's sample.
        var historical = Floods(database.EligibleReceptions)
            .Where(reception =>
                reception.ArrivedAt >= baselineFrom && reception.ArrivedAt < baselineTo
            )
            .Where(reception =>
                usableStarts.Contains(
                    ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
                )
            );
        var habitual = await database
            .Observers.Where(o => candidates.Contains(o.Id))
            .SelectMany(o =>
                historical
                    .Where(r => r.ObserverId == o.Id)
                    .Select(r => r.Packet!.ContentId)
                    .Distinct()
                    .OrderBy(id => id)
                    .Take(PayloadSampleLimit)
                    .Select(id => new { ObserverId = o.Id, ContentId = id })
            )
            .ToArrayAsync(cancellationToken);
        var payloads = habitual
            .GroupBy(row => row.ObserverId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.ContentId).ToHashSet()
            );
        var union = payloads.Values.SelectMany(contents => contents).Distinct().ToArray();
        if (union.Length == 0)
        {
            return [];
        }
        var baseline = await historical
            .Where(reception => union.Contains(reception.Packet!.ContentId))
            .Select(reception => new { reception.ObserverId, reception.Packet!.ContentId })
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var listeners = baseline
            .GroupBy(row => row.ContentId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.ObserverId).ToArray()
            );
        var peers = new Dictionary<Guid, Guid[]>();
        foreach (var (candidate, contents) in payloads)
        {
            var shared = new Dictionary<Guid, int>();
            foreach (var content in contents)
            {
                if (!listeners.TryGetValue(content, out var observers))
                {
                    continue;
                }
                foreach (var observer in observers)
                {
                    if (observer != candidate)
                    {
                        shared[observer] = shared.GetValueOrDefault(observer) + 1;
                    }
                }
            }
            peers[candidate] = shared
                .Where(pair => pair.Value >= MinimumSharedPayloads)
                .Select(pair => pair.Key)
                .ToArray();
        }
        var allPeers = peers.Values.SelectMany(ids => ids).Distinct().ToArray();
        if (allPeers.Length == 0)
        {
            return [];
        }
        // Fresh floods by a habitual peer are evidence the region still carries
        // traffic, even when none repeats a historical payload.
        var active = await Floods(database.EligibleReceptions)
            .Where(reception =>
                allPeers.Contains(reception.ObserverId)
                && reception.ArrivedAt >= from
                && reception.ArrivedAt < to
            )
            .GroupBy(reception => reception.ObserverId)
            .Select(group => new { ObserverId = group.Key, Receptions = group.LongCount() })
            .ToArrayAsync(cancellationToken);
        var current = active.ToDictionary(row => row.ObserverId, row => row.Receptions);
        var evidence = new Dictionary<Guid, (int Count, long Receptions)>();
        foreach (var (candidate, sharedPeers) in peers)
        {
            var hearing = sharedPeers.Where(current.ContainsKey).ToArray();
            evidence[candidate] = (hearing.Length, hearing.Sum(peer => current[peer]));
        }
        return evidence;
    }

    private static IQueryable<MeshPacketReception> Floods(IQueryable<MeshPacketReception> rows) =>
        rows.Where(reception =>
            reception.Packet != null
            && reception.Packet.Type != PacketType.Trace
            && reception.Packet.Type != PacketType.Advert
            && (
                reception.Packet.RouteType == RouteType.Flood
                || reception.Packet.RouteType == RouteType.TransportFlood
            )
        );

    // One read for all observers that record a noise floor. The window is bounded
    // and the latest sample per node is chosen in memory.
    private static async Task<Dictionary<Guid, double>> NoiseFloorsAsync(
        TrackingDbContext database,
        Snapshot[] observers,
        Instant from,
        Instant to,
        CancellationToken cancellationToken
    )
    {
        if (observers.Length == 0)
        {
            return [];
        }
        var keys = observers.Select(observer => observer.PublicKey).ToArray();
        var rows = await database
            .DeviceMeasurements.AsNoTracking()
            .Where(measurement =>
                measurement.Metric == DeviceMetric.NoiseFloor
                && measurement.Source == MeasurementSource.ObserverStatus
                && measurement.ArrivedAt >= from
                && measurement.ArrivedAt < to
                && database.MeshNodes.Any(node =>
                    node.Id == measurement.NodeId && keys.Contains(node.PublicKey)
                )
            )
            .Join(
                database.MeshNodes.AsNoTracking(),
                measurement => measurement.NodeId,
                node => node.Id,
                (measurement, node) =>
                    new
                    {
                        node.PublicKey,
                        measurement.SampledAt,
                        measurement.Value,
                    }
            )
            .ToArrayAsync(cancellationToken);
        var latest = new Dictionary<string, (Instant? SampledAt, decimal Value)>();
        foreach (var row in rows)
        {
            var key = Convert.ToHexString(row.PublicKey);
            if (
                !latest.TryGetValue(key, out var current)
                || (
                    row.SampledAt is { } sampled
                    && (current.SampledAt is not { } previous || sampled > previous)
                )
            )
            {
                latest[key] = (row.SampledAt, row.Value);
            }
        }
        var floors = new Dictionary<Guid, double>();
        foreach (var observer in observers)
        {
            if (latest.TryGetValue(Convert.ToHexString(observer.PublicKey), out var found))
            {
                floors[observer.Id] = (double)found.Value;
            }
        }
        return floors;
    }

    private static Task<Instant[]> CompleteStartsAsync(
        TrackingDbContext database,
        Instant[] starts,
        CancellationToken cancellationToken
    ) =>
        TrafficCoverage
            .Complete(database)
            .Where(hour => starts.Contains(hour.Start))
            .Select(hour => hour.Start)
            .ToArrayAsync(cancellationToken);

    private static async Task<bool> CompleteAsync(
        TrackingDbContext database,
        Instant[] starts,
        CancellationToken cancellationToken
    )
    {
        var complete = await CompleteStartsAsync(database, starts, cancellationToken);
        return complete.Length == starts.Length;
    }

    private static bool TryCurrent(
        Dictionary<(Guid ObserverId, Instant Start), HourTotals?> hours,
        Guid observerId,
        Instant[] starts,
        out Current current
    )
    {
        current = default!;
        if (
            !TryHour(hours, observerId, starts[0], out var earlier)
            || !TryHour(hours, observerId, starts[1], out var later)
        )
        {
            return false;
        }
        current = new(
            earlier.Receptions,
            later.Receptions,
            Minimum(earlier.MinimumRssi, later.MinimumRssi),
            Maximum(earlier.MaximumRssi, later.MaximumRssi)
        );
        return true;
    }

    private static bool TryHour(
        Dictionary<(Guid ObserverId, Instant Start), HourTotals?> hours,
        Guid observerId,
        Instant start,
        out HourTotals totals
    )
    {
        if (hours.TryGetValue((observerId, start), out var stored) && stored is null)
        {
            totals = default!;
            return false;
        }
        // A complete hour without an observer row is a measured zero.
        totals = stored ?? new(0, null, null);
        return true;
    }

    private static HourTotals? TryReadTotals(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var receptions =
                root.TryGetProperty("Receptions", out var value) && value.TryGetInt64(out var count)
                    ? count
                    : 0;
            return new(receptions, Signal(root, "Minimum"), Signal(root, "Maximum"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Signal(JsonElement root, string field) =>
        root.TryGetProperty("Rssi", out var rssi)
        && rssi.ValueKind == JsonValueKind.Object
        && rssi.TryGetProperty(field, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out var number)
            ? number
            : null;

    private static double? Minimum(double? left, double? right) =>
        left is { } first && right is { } second ? Math.Min(first, second) : left ?? right;

    private static double? Maximum(double? left, double? right) =>
        left is { } first && right is { } second ? Math.Max(first, second) : left ?? right;

    private record Snapshot(
        Guid Id,
        byte[] PublicKey,
        Instant? LastStatusArrival,
        long? StatusIntervalSeconds
    );

    private record BaselineDay(Instant First, Instant Second);

    private record StoredHour(Guid ObserverId, Instant Start, string Totals);

    private record HourTotals(long Receptions, double? MinimumRssi, double? MaximumRssi);

    private record Current(
        long EarlierReceptions,
        long LaterReceptions,
        double? MinimumRssi,
        double? MaximumRssi
    );

    private record Evidence(
        Instant From,
        Instant To,
        Instant BaselineFrom,
        Instant BaselineTo,
        int BaselineDays,
        long Receptions,
        double? MinimumRssi,
        double? MaximumRssi
    );

    private record Evaluation(
        Guid ObserverId,
        Status Status,
        Evidence Value,
        long ExpectedReceptions,
        int PeerCount,
        long PeerReceptions,
        double? NoiseFloor
    )
    {
        public Instant From => Value.From;
        public Instant To => Value.To;
        public Instant BaselineFrom => Value.BaselineFrom;
        public Instant BaselineTo => Value.BaselineTo;
        public int BaselineDays => Value.BaselineDays;
        public long Receptions => Value.Receptions;
        public double? MinimumRssi => Value.MinimumRssi;
        public double? MaximumRssi => Value.MaximumRssi;
    }

    private enum Status
    {
        Fault,
        Insufficient,
        Stable,
        Recovered,
        NoBaseline,
    }
}
