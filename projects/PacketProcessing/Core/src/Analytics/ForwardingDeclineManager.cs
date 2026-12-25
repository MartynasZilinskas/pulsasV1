using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A verified advert proves only that a repeater is powered and transmitting. This
// detector compares the forwarding it is strongly credited with over the last two
// complete UTC hours with the same clock hours on the prior seven days. A warning
// also requires the region to carry its usual non-advert flood traffic and every
// observer that normally hears the repeater to be reporting with current traffic,
// so a quiet mesh, a missing listener and a repeater that stopped advertising stay
// separate.
public class ForwardingDeclineManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    NodeLifecyclePolicy lifecycle,
    HopPrefixPolicy hops,
    HistoryRetention retention
) : IForwardingDeclineManager
{
    private static readonly Duration Width = Duration.FromHours(1);

    // One batch is one unit of work with one pair of coordination locks, so the
    // network-wide identity lock is never held for the whole catalogue.
    private const int BatchSize = 256;

    // Seven days of the same two clock hours, with at least three usable days.
    private const int BaselineWindowDays = 7;
    private const int MinimumBaselineDays = 3;

    // Forwarding is only judged when the repeater normally forwarded enough in both
    // hours. A material drop must hold in both hours, and recovery needs both hours
    // back at half of their usual volume.
    private const long MinimumBaselineHourForwarded = 5;
    private const double MaterialDropFraction = 0.25;
    private const double HealthyFraction = 0.5;

    // Regional traffic must remain at half of its usual volume in both hours. A quiet
    // region explains the missing forwarding and is never a repeater warning.
    private const double RegionalFraction = 0.5;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var from = end - Width * 2;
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
            // Evidence comes from one repeatable snapshot taken after the gates. A
            // late reception committed after this point is deliberately invisible here
            // and is seen by the next check instead, so one batch never mixes totals
            // from two different views of the same hour.
            await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
            await using var snapshot = await evidence.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
            var nodes = await CandidatesAsync(evidence, after, cancellationToken);
            if (nodes.Length == 0)
            {
                break;
            }
            var window = await ReadWindowAsync(evidence, now, from, end, cancellationToken);
            await EvaluateAsync(database, evidence, nodes, now, window, cancellationToken);
            await database.SaveChangesAsync(cancellationToken);
            await snapshot.CommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            after = nodes[^1].Id;
            if (nodes.Length < BatchSize)
            {
                break;
            }
        }
    }

    // Keyset paging over the stable candidate identifiers. Freshness and evidence are
    // judged per batch so an existing occurrence can turn unknown, but the filters run
    // with every page and a node that stops qualifying simply leaves the catalogue.
    private static async Task<Snapshot[]> CandidatesAsync(
        TrackingDbContext database,
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        // Only a signed repeater role can produce a verified advert time. An observer
        // sharing the key is not a repeater, and moderation removes the identity from
        // statistical participation entirely.
        var query = database
            .MeshNodes.AsNoTracking()
            .Where(node =>
                node.Role == NodeRole.Repeater
                && node.AdvertMetadataTimestamp != null
                && !database.Observers.Any(observer => observer.PublicKey == node.PublicKey)
                && !database.IdentityPolicies.Any(policy => policy.PublicKey == node.PublicKey)
            );
        if (after is { } cursor)
        {
            query = query.Where(node => node.Id > cursor);
        }
        return await query
            .OrderBy(node => node.Id)
            .Take(BatchSize)
            .Select(node => new Snapshot(node.Id, node.AdvertMetadataTimestamp))
            .ToArrayAsync(cancellationToken);
    }

    // All network-wide hour bookkeeping is read from the same snapshot as the rest of
    // the batch evidence.
    private async Task<Window> ReadWindowAsync(
        TrackingDbContext database,
        Instant now,
        Instant from,
        Instant end,
        CancellationToken cancellationToken
    )
    {
        var currentStarts = new[] { from, end - Width };
        var days = new List<BaselineDay>(BaselineWindowDays);
        var evidenceFrom = now - retention.Detail;
        for (var offset = 1; offset <= BaselineWindowDays; offset++)
        {
            var first = from - Duration.FromDays(offset);
            if (first < evidenceFrom)
            {
                continue;
            }
            days.Add(new(first, first + Width));
        }
        var starts = currentStarts
            .Concat(days.SelectMany(day => new[] { day.First, day.Second }))
            .Distinct()
            .ToArray();
        // Hours listed by the pruning marker can never be rebuilt, and an hour is only
        // complete when every source reception has been compacted. A late arrival
        // therefore makes its hour unknown instead of measured zero.
        var complete = (
            await TrafficCoverage
                .Complete(database)
                .Where(hour =>
                    starts.Contains(hour.Start) && hour.MinimumHopPrefixBytes == hops.MinimumBytes
                )
                .Select(hour => hour.Start)
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
        var pruned = (
            await database
                .TrafficPruningHours.Where(hour => starts.Contains(hour.Start))
                .Select(hour => hour.Start)
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
        var usable = days.Where(day =>
                complete.Contains(day.First)
                && complete.Contains(day.Second)
                && !pruned.Contains(day.First)
                && !pruned.Contains(day.Second)
            )
            .ToArray();
        var currentComplete = currentStarts.All(start =>
            complete.Contains(start) && !pruned.Contains(start)
        );
        return new Window(from, end, currentStarts, currentComplete, usable);
    }

    private async Task EvaluateAsync(
        TrackingDbContext database,
        TrackingDbContext evidence,
        Snapshot[] nodes,
        Instant now,
        Window window,
        CancellationToken cancellationToken
    )
    {
        var nodeIds = nodes.Select(node => node.Id).ToArray();
        var currentStarts = window.CurrentStarts;
        var usable = window.UsableDays;
        // Current findings and their writes stay on the writing context so the unique
        // open marker and recovery are based on the row actually being updated.
        var open = await database
            .ForwardingDeclineFindings.Where(finding =>
                finding.Open == true && nodeIds.Contains(finding.NodeId)
            )
            .ToDictionaryAsync(finding => finding.NodeId, cancellationToken);
        if (!window.CurrentComplete || usable.Length < MinimumBaselineDays)
        {
            MarkUnavailable(open.Values, nodes, now);
            return;
        }
        var baselineStarts = usable
            .SelectMany(day => new[] { day.First, day.Second })
            .Distinct()
            .ToArray();
        var readStarts = baselineStarts.Concat(currentStarts).Distinct().ToArray();
        var relays = await (
            from relay in evidence.RelayTrafficHours.AsNoTracking()
            join hour in evidence.TrafficHours on relay.Start equals hour.Start
            where
                nodeIds.Contains(relay.NodeId)
                && readStarts.Contains(relay.Start)
                && hour.MinimumHopPrefixBytes == hops.MinimumBytes
            select new RelayRow(relay.NodeId, relay.Start, relay.NonAdvertPayloads)
        ).ToArrayAsync(cancellationToken);
        var forwarded = relays.ToDictionary(row => (row.NodeId, row.Start), row => row.Payloads);
        // The observers that normally hear this repeater are established from the same
        // baseline hours. One batched read covers every node in the batch.
        var baselineFrom = baselineStarts.Min();
        var baselineTo = baselineStarts.Max() + Width;
        var usualRows = await (
            from observation in evidence.NeighbourObservations.AsNoTracking()
            join reception in evidence.EligibleReceptions
                on observation.SourceReceptionId equals reception.Id
            join observer in evidence.Observers on reception.ObserverId equals observer.Id
            where
                nodeIds.Contains(observation.AdvertiserNodeId)
                && reception.ArrivedAt >= baselineFrom
                && reception.ArrivedAt < baselineTo
                && baselineStarts.Contains(
                    ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
                )
                && !evidence.IdentityPolicies.Any(policy => policy.PublicKey == observer.PublicKey)
            select new UsualObserver(
                observation.AdvertiserNodeId,
                observer.Id,
                reception.RegionCode,
                observer.LastStatusArrival,
                observer.StatusIntervalSeconds,
                observer.OnlineSince,
                evidence.ObserverReceptionFindings.Any(finding =>
                    finding.ObserverId == observer.Id && finding.Open == true
                )
                    || evidence.ObserverReportFindings.Any(finding =>
                        finding.ObserverId == observer.Id && finding.Open == true
                    )
            )
        )
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var usual = usualRows
            .GroupBy(row => row.NodeId)
            .ToDictionary(
                group => group.Key,
                group => group.DistinctBy(row => row.ObserverId).ToArray()
            );
        // A repeater usually hears one region. Use the region reporting most of its
        // usual observers, so the regional comparison cannot mix unrelated areas.
        var nodeRegions = usualRows
            .GroupBy(row => row.NodeId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .GroupBy(row => row.Region)
                        .OrderByDescending(region =>
                            region.Select(row => row.ObserverId).Distinct().Count()
                        )
                        .ThenBy(region => region.Key, StringComparer.Ordinal)
                        .Select(region => region.Key)
                        .FirstOrDefault()
            );
        // Status alone does not prove that a listener still hears the region. A usual
        // observer must have contributed non-advert flood traffic in both current
        // hours, not only reported a fresh status.
        var usualIds = usualRows.Select(row => row.ObserverId).Distinct().ToArray();
        var windowFrom = window.From;
        Contribution[] contributionRows =
            usualIds.Length == 0
                ? []
                : await (
                    from reception in evidence.EligibleReceptions
                    join packet in evidence.MeshPackets on reception.PacketId equals packet.Id
                    where
                        usualIds.Contains(reception.ObserverId)
                        && reception.ArrivedAt >= windowFrom
                        && reception.ArrivedAt < window.End
                        && currentStarts.Contains(
                            ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
                        )
                        && packet.Type != PacketType.Advert
                        && packet.Type != PacketType.Trace
                        && (
                            packet.RouteType == RouteType.Flood
                            || packet.RouteType == RouteType.TransportFlood
                        )
                    select new Contribution(
                        reception.ObserverId,
                        reception.RegionCode,
                        ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
                    )
                )
                    .Distinct()
                    .ToArrayAsync(cancellationToken);
        var contributions = contributionRows.ToHashSet();
        var prepared = new List<Prepared>(nodes.Length);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = open.GetValueOrDefault(node.Id);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var advertAt = Instant.FromUnixTimeSeconds(node.SignedAt!.Value);
            // A repeater that no longer advertises is judged by the repeater activity
            // check. Only an active advert can confirm a forwarding decline.
            if (now - advertAt >= lifecycle.Repeater.StaleAfter)
            {
                if (finding is not null)
                {
                    finding.CheckedAt = now;
                    finding.InsufficientEvidence = true;
                }
                continue;
            }
            var currentFirst = Forwarded(forwarded, node.Id, currentStarts[0]);
            var currentSecond = Forwarded(forwarded, node.Id, currentStarts[1]);
            double baselineFirst = 0;
            double baselineSecond = 0;
            var observedDays = new List<BaselineDay>(usable.Length);
            foreach (var day in usable)
            {
                // A day is only this repeater's baseline when both hours actually
                // carry a relay row. One busy day before a newcomer appears cannot be
                // averaged with unobserved days to invent a usual volume.
                if (
                    !forwarded.ContainsKey((node.Id, day.First))
                    || !forwarded.ContainsKey((node.Id, day.Second))
                )
                {
                    continue;
                }
                baselineFirst += Forwarded(forwarded, node.Id, day.First);
                baselineSecond += Forwarded(forwarded, node.Id, day.Second);
                observedDays.Add(day);
            }
            if (observedDays.Count < MinimumBaselineDays)
            {
                // A repeater without enough observed days has no usual volume to lose.
                if (finding is not null)
                {
                    finding.CheckedAt = now;
                    finding.InsufficientEvidence = true;
                }
                continue;
            }
            var expectedFirst = baselineFirst / observedDays.Count;
            var expectedSecond = baselineSecond / observedDays.Count;
            if (
                expectedFirst < MinimumBaselineHourForwarded
                || expectedSecond < MinimumBaselineHourForwarded
            )
            {
                // A repeater without enough prior activity has no usual volume to lose.
                if (finding is not null)
                {
                    finding.CheckedAt = now;
                    finding.InsufficientEvidence = true;
                }
                continue;
            }
            var observers = usual.GetValueOrDefault(node.Id) ?? [];
            var reporting = observers.Count(observer => IsReporting(observer, now));
            var region = nodeRegions.GetValueOrDefault(node.Id);
            // Every listener that normally hears this repeater must have contributed
            // non-advert flood traffic in both current hours. Accepting one listener
            // per hour would let two partly covered listeners imitate one healthy one.
            var contributed =
                observers.Length > 0
                && observers.All(observer =>
                    region is not null
                    && contributions.Contains(
                        new Contribution(observer.ObserverId, region, currentStarts[0])
                    )
                    && contributions.Contains(
                        new Contribution(observer.ObserverId, region, currentStarts[1])
                    )
                );
            var covered = observers.Length > 0 && reporting == observers.Length && contributed;
            var low = MateriallyDropped(currentFirst, currentSecond, expectedFirst, expectedSecond);
            var healthy =
                currentFirst >= expectedFirst * HealthyFraction
                && currentSecond >= expectedSecond * HealthyFraction;
            prepared.Add(
                new Prepared(
                    node,
                    finding,
                    advertAt,
                    currentFirst,
                    currentSecond,
                    expectedFirst,
                    expectedSecond,
                    observedDays.ToArray(),
                    observers,
                    reporting,
                    covered,
                    low,
                    healthy,
                    region
                )
            );
        }
        // Regional history is only read for repeaters that have a drop to explain or
        // an open occurrence to refresh, and only for their own regions. This keeps the
        // bounded raw aggregation out of batches that cannot produce a finding.
        var regions = prepared
            .Where(item => item.Region is not null && (item.Low || item.Finding is not null))
            .Select(item => item.Region!)
            .Distinct()
            .ToArray();
        var regional =
            regions.Length == 0
                ? new Dictionary<(string Region, Instant Start), long>()
                : await RegionalAsync(evidence, window, regions, cancellationToken);
        foreach (var item in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var regionCurrentFirst = Regional(regional, item.Region, currentStarts[0]);
            var regionCurrentSecond = Regional(regional, item.Region, currentStarts[1]);
            double regionFirst = 0;
            double regionSecond = 0;
            // Regional history uses the same days as this repeater's forwarding
            // baseline. A globally complete day that carries no relay row for this
            // repeater says nothing about its usual regional activity.
            foreach (var day in item.ObservedDays)
            {
                regionFirst += Regional(regional, item.Region, day.First);
                regionSecond += Regional(regional, item.Region, day.Second);
            }
            var expectedRegionFirst = regionFirst / item.ObservedDays.Length;
            var expectedRegionSecond = regionSecond / item.ObservedDays.Length;
            // Without a regional baseline there is nothing to prove that the mesh
            // around the repeater was active, so a drop stays unknown.
            var regionBusy =
                expectedRegionFirst > 0
                && expectedRegionSecond > 0
                && regionCurrentFirst >= expectedRegionFirst * RegionalFraction
                && regionCurrentSecond >= expectedRegionSecond * RegionalFraction;
            var insufficient = !item.Covered || !regionBusy;
            var totalForwarded = item.CurrentFirst + item.CurrentSecond;
            var totalExpected = (long)Math.Round(item.ExpectedFirst + item.ExpectedSecond);
            var totalRegional = regionCurrentFirst + regionCurrentSecond;
            var totalExpectedRegional = (long)
                Math.Round(expectedRegionFirst + expectedRegionSecond);
            if (item.Finding is null)
            {
                // A group of only steady hours is an ordinary change, not an occurrence.
                if (!item.Low)
                {
                    continue;
                }
                database.ForwardingDeclineFindings.Add(
                    new ForwardingDeclineFinding
                    {
                        Id = GuidV7.Create(clock),
                        NodeId = item.Node.Id,
                        Open = true,
                        DetectedAt = now,
                        CheckedAt = now,
                        From = window.From,
                        To = window.End,
                        LastAdvert = item.AdvertAt,
                        Forwarded = totalForwarded,
                        ExpectedForwarded = totalExpected,
                        RegionalTraffic = totalRegional,
                        ExpectedRegionalTraffic = totalExpectedRegional,
                        ReportingObservers = item.Reporting,
                        UsualObservers = item.Observers.Length,
                        BaselineDays = item.ObservedDays.Length,
                        MinimumHopPrefixBytes = hops.MinimumBytes,
                        InsufficientEvidence = insufficient,
                    }
                );
                continue;
            }
            item.Finding.CheckedAt = now;
            item.Finding.From = window.From;
            item.Finding.To = window.End;
            item.Finding.LastAdvert = item.AdvertAt;
            item.Finding.Forwarded = totalForwarded;
            item.Finding.ExpectedForwarded = totalExpected;
            item.Finding.RegionalTraffic = totalRegional;
            item.Finding.ExpectedRegionalTraffic = totalExpectedRegional;
            item.Finding.ReportingObservers = item.Reporting;
            item.Finding.UsualObservers = item.Observers.Length;
            item.Finding.BaselineDays = item.ObservedDays.Length;
            item.Finding.MinimumHopPrefixBytes = hops.MinimumBytes;
            // Two healthy hours are positive evidence that forwarding resumed. Missing
            // regional or observer coverage never closes an occurrence on its own.
            if (item.Healthy)
            {
                item.Finding.Open = null;
                item.Finding.RecoveredAt = now;
                item.Finding.InsufficientEvidence = false;
                continue;
            }
            item.Finding.InsufficientEvidence =
                insufficient || (item.Finding.InsufficientEvidence && !item.Low);
        }
    }

    // Only the regions of this batch's dropped or open candidates are read. The result
    // is grouped region/hour and discarded when the batch commits.
    private static async Task<Dictionary<(string Region, Instant Start), long>> RegionalAsync(
        TrackingDbContext database,
        Window window,
        string[] regions,
        CancellationToken cancellationToken
    )
    {
        var baselineStarts = window
            .UsableDays.SelectMany(day => new[] { day.First, day.Second })
            .Distinct()
            .ToArray();
        var readStarts = baselineStarts.Concat(window.CurrentStarts).Distinct().ToArray();
        var first = readStarts.Min();
        var last = readStarts.Max() + Width;
        var rows = await (
            from reception in database.EligibleReceptions
            join packet in database.MeshPackets on reception.PacketId equals packet.Id
            where
                regions.Contains(reception.RegionCode)
                && reception.ArrivedAt >= first
                && reception.ArrivedAt < last
                && readStarts.Contains(
                    ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
                )
                && packet.Type != PacketType.Advert
                && packet.Type != PacketType.Trace
                && (
                    packet.RouteType == RouteType.Flood
                    || packet.RouteType == RouteType.TransportFlood
                )
            group new { packet.ContentId } by new
            {
                reception.RegionCode,
                Start = ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch),
            } into regionHour
            select new RegionalRow(
                regionHour.Key.RegionCode,
                regionHour.Key.Start,
                regionHour.Select(row => row.ContentId).Distinct().LongCount()
            )
        ).ToArrayAsync(cancellationToken);
        return rows.ToDictionary(row => (row.Region, row.Start), row => row.Payloads);
    }

    private static void MarkUnavailable(
        IEnumerable<ForwardingDeclineFinding> open,
        Snapshot[] nodes,
        Instant now
    )
    {
        var ids = nodes.Select(node => node.Id).ToHashSet();
        foreach (var finding in open)
        {
            if (ids.Contains(finding.NodeId) && finding.CheckedAt <= now)
            {
                finding.CheckedAt = now;
                finding.InsufficientEvidence = true;
            }
        }
    }

    private static long Forwarded(
        Dictionary<(Guid NodeId, Instant Start), long> rows,
        Guid nodeId,
        Instant start
    ) => rows.GetValueOrDefault((nodeId, start));

    private static long Regional(
        Dictionary<(string Region, Instant Start), long> rows,
        string? region,
        Instant start
    ) => region is null ? 0 : rows.GetValueOrDefault((region, start));

    // A repeater's forwarding has materially dropped only when both compared hours fall
    // to a quarter of their usual volume. One quiet hour is an ordinary change.
    internal static bool MateriallyDropped(
        long currentFirst,
        long currentSecond,
        double expectedFirst,
        double expectedSecond
    ) =>
        currentFirst <= expectedFirst * MaterialDropFraction
        && currentSecond <= expectedSecond * MaterialDropFraction;

    // A listener still reports when its status arrival fits the cadence it established,
    // it is not explicitly offline, and its own feed is not currently flagged.
    private static bool IsReporting(UsualObserver observer, Instant now) =>
        !observer.Unreliable
        && observer.OnlineSince != null
        && observer.LastStatusArrival is { } arrival
        && observer.StatusIntervalSeconds is { } interval
        && !ObserverReportManager.IsStale(now, arrival, interval);

    private record Window(
        Instant From,
        Instant End,
        Instant[] CurrentStarts,
        bool CurrentComplete,
        BaselineDay[] UsableDays
    );

    private record Snapshot(Guid Id, long? SignedAt);

    private record BaselineDay(Instant First, Instant Second);

    private record RelayRow(Guid NodeId, Instant Start, long Payloads);

    private record UsualObserver(
        Guid NodeId,
        Guid ObserverId,
        string Region,
        Instant? LastStatusArrival,
        long? StatusIntervalSeconds,
        Instant? OnlineSince,
        bool Unreliable
    );

    private record RegionalRow(string Region, Instant Start, long Payloads);

    private record Contribution(Guid ObserverId, string Region, Instant Start);

    private record Prepared(
        Snapshot Node,
        ForwardingDeclineFinding? Finding,
        Instant AdvertAt,
        long CurrentFirst,
        long CurrentSecond,
        double ExpectedFirst,
        double ExpectedSecond,
        BaselineDay[] ObservedDays,
        UsualObserver[] Observers,
        int Reporting,
        bool Covered,
        bool Low,
        bool Healthy,
        string? Region
    );
}
