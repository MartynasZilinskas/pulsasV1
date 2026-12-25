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

// A repeater can forward for days without sending a new advert. This detector keeps
// the signed advert time and strongly attributed forwarding apart, and only calls
// the node quiet when both have stopped for at least the repeater lifecycle allows
// while the observers that normally hear it are still reporting. Missing observer
// coverage records the silence as unknown rather than evidence of a fault.
public class RepeaterActivityManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    NodeLifecyclePolicy lifecycle,
    HopPrefixPolicy hops,
    HistoryRetention retention
) : IRepeaterActivityManager
{
    // A batch is one transaction and one pair of coordination locks, so the check
    // never holds the network-wide identity lock for the whole catalogue.
    private const int BatchSize = 256;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Forwarding evidence exists only inside the retained detail window. A shorter
        // window cannot prove that nothing was forwarded for the whole lifecycle
        // limit, so an unresolved occurrence becomes unknown instead of a warning.
        var canEstablishSilence = retention.Detail >= lifecycle.Repeater.StaleAfter;
        Guid? after = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Delivery and maintenance create one context per unit of work. One batch
            // is one unit of work and must not share change tracking with either.
            await using var database = await databases.CreateDbContextAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            await IdentityGate.AcquireAsync(database, false, cancellationToken);
            await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
            var nodes = await CandidatesAsync(database, after, cancellationToken);
            if (nodes.Length == 0)
            {
                break;
            }
            await EvaluateAsync(database, nodes, now, canEstablishSilence, cancellationToken);
            await database.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            after = nodes[^1].Id;
            if (nodes.Length < BatchSize)
            {
                break;
            }
        }
    }

    // Keyset paging over the stable candidate identifiers. The filters run with every
    // page, so a node that stops qualifying mid-check simply leaves the catalogue.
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

    private async Task EvaluateAsync(
        TrackingDbContext database,
        Snapshot[] nodes,
        Instant now,
        bool canEstablishSilence,
        CancellationToken cancellationToken
    )
    {
        var nodeIds = nodes.Select(node => node.Id).ToArray();
        var window = now - retention.Detail;
        var hearings = await HearingsAsync(database, nodeIds, window, cancellationToken);
        var forwarding = await ForwardingAsync(database, nodeIds, window, cancellationToken);
        // Every unresolved occurrence stays Open: the unique marker permits exactly one
        // per node, and CoverageUnknown carries the difference between a warning and an
        // unknown silence. Recovery clears Open and records the instant.
        var current = await database
            .RepeaterActivityFindings.Where(finding =>
                finding.Open == true && nodeIds.Contains(finding.NodeId)
            )
            .ToDictionaryAsync(finding => finding.NodeId, cancellationToken);
        var limit = (long)lifecycle.Repeater.StaleAfter.TotalSeconds;
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = current.GetValueOrDefault(node.Id);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var observers = hearings.GetValueOrDefault(node.Id) ?? [];
            var reporting = Reporting(observers, now);
            // Any usual observer that is not reporting leaves the silence explainable
            // by the missing listener, so the detector never calls that a quiet node.
            var covered = observers.Length > 0 && reporting == observers.Length;
            var advertAt = Instant.FromUnixTimeSeconds(node.SignedAt!.Value);
            var forwarded = forwarding.TryGetValue(node.Id, out var latest)
                ? latest
                : (Instant?)null;
            // Both signs of life must be at or older than the repeater lifecycle allows.
            // A fresh advert or a fresh forwarded packet is enough to stay quiet.
            var quiet =
                canEstablishSilence
                && now - advertAt >= lifecycle.Repeater.StaleAfter
                && (forwarded is not { } last || now - last >= lifecycle.Repeater.StaleAfter);
            if (finding is null)
            {
                // A node nobody has heard cannot be judged; a known listener that is
                // silent makes the silence unknown from the outset.
                if (quiet && observers.Length > 0)
                {
                    database.RepeaterActivityFindings.Add(
                        Occurrence(
                            node.Id,
                            advertAt,
                            forwarded,
                            observers.Length,
                            reporting,
                            limit,
                            now,
                            coverageUnknown: !covered
                        )
                    );
                }
                continue;
            }
            // A delayed advert or a newly processed reception is affirmative evidence
            // even when it was signed or arrived before the detection. Once it also
            // lifts the node out of the quiet interval, the warning no longer holds.
            var newEvidence =
                advertAt > finding.LastAdvert
                || (
                    forwarded is { } currentForwarding
                    && (finding.LastForwarding is not { } recorded || currentForwarding > recorded)
                );
            if (newEvidence && !quiet)
            {
                finding.Open = null;
                finding.RecoveredAt = now;
                // Direct activity settles the question even while the observers are
                // quiet, so the closed occurrence is not left marked unknown.
                finding.CoverageUnknown = false;
            }
            else if (!canEstablishSilence || !covered)
            {
                // A longer lifecycle limit cannot make lost coverage reliable.
                finding.CoverageUnknown = true;
            }
            else if (quiet)
            {
                // Coverage uncertainty turns a warning into an unknown silence, and
                // restored coverage turns it back into a warning.
                finding.CoverageUnknown = false;
            }
            finding.CheckedAt = now;
            // Forwarding must never move the signed advert time, which only the advert
            // manager writes. Both values are recomputed from current eligible evidence
            // so suppressed, moderated or now-ambiguous forwarding is not retained.
            finding.LastAdvert = advertAt;
            finding.LastForwarding = forwarded;
            finding.ReportingObservers = reporting;
            finding.UsualObservers = observers.Length;
            finding.MinimumHopPrefixBytes = hops.MinimumBytes;
        }
    }

    private RepeaterActivityFinding Occurrence(
        Guid nodeId,
        Instant advertAt,
        Instant? lastForwarding,
        int usualObservers,
        int reporting,
        long limit,
        Instant now,
        bool coverageUnknown
    ) =>
        new()
        {
            Id = GuidV7.Create(clock),
            NodeId = nodeId,
            Open = true,
            DetectedAt = now,
            CheckedAt = now,
            LastAdvert = advertAt,
            LastForwarding = lastForwarding,
            LimitSeconds = limit,
            ReportingObservers = reporting,
            UsualObservers = usualObservers,
            MinimumHopPrefixBytes = hops.MinimumBytes,
            CoverageUnknown = coverageUnknown,
        };

    // The observers that normally hear this repeater, with the arrival cadence of
    // their own status feed. Only suppression-eligible hearings establish a listener;
    // an open missing-feed or receiver finding keeps it in the baseline but prevents
    // it from confirming silence. One batched read for every node in the batch.
    private static async Task<Dictionary<Guid, Hearing[]>> HearingsAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        Instant window,
        CancellationToken cancellationToken
    )
    {
        var rows = await (
            from observation in database.NeighbourObservations.AsNoTracking()
            join reception in database.EligibleReceptions
                on observation.SourceReceptionId equals reception.Id
            join observer in database.Observers on observation.ObserverId equals observer.Id
            where
                nodeIds.Contains(observation.AdvertiserNodeId)
                && reception.ArrivedAt >= window
                && !database.IdentityPolicies.Any(policy => policy.PublicKey == observer.PublicKey)
            select new Hearing(
                observation.AdvertiserNodeId,
                observer.Id,
                observer.LastStatusArrival,
                observer.StatusIntervalSeconds,
                observer.OnlineSince,
                database.ObserverReceptionFindings.Any(finding =>
                    finding.ObserverId == observer.Id && finding.Open == true
                )
                    || database.ObserverReportFindings.Any(finding =>
                        finding.ObserverId == observer.Id && finding.Open == true
                    )
            )
        )
            .Distinct()
            .ToArrayAsync(cancellationToken);
        return rows.GroupBy(row => row.NodeId)
            .ToDictionary(group => group.Key, group => group.ToArray());
    }

    // The same strongly attributed forwarding as the repeater traffic read: an
    // eligible flood with a path prefix wide enough to name one node, resolved to
    // this repeater. Ambiguous prefixes never enter the resolved hops, and traces are
    // not forwarded floods. One aggregate for every node in the batch.
    private async Task<Dictionary<Guid, Instant>> ForwardingAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        Instant window,
        CancellationToken cancellationToken
    )
    {
        var rows = await (
            from hop in ResolvedHopManager.Unrestricted(database)
            join reception in database.EligibleReceptions on hop.ReceptionId equals reception.Id
            join packet in database.MeshPackets on reception.PacketId equals packet.Id
            where
                nodeIds.Contains(hop.NodeId)
                && reception.ArrivedAt >= window
                && packet.PathPrefixWidth >= hops.MinimumBytes
                && packet.Type != PacketType.Trace
                && (
                    packet.RouteType == RouteType.Flood
                    || packet.RouteType == RouteType.TransportFlood
                )
            group reception by hop.NodeId into byNode
            select new { NodeId = byNode.Key, Last = byNode.Max(row => row.ArrivedAt) }
        ).ToArrayAsync(cancellationToken);
        return rows.ToDictionary(row => row.NodeId, row => row.Last);
    }

    // A listener still reports when its status arrival fits the cadence it established
    // with the report check, it is not explicitly offline, and its own feed is not
    // currently flagged. The publisher's timestamp is not used: a delayed or skewed
    // clock would decide coverage.
    private static int Reporting(Hearing[] observers, Instant now) =>
        observers.Count(observer =>
            !observer.Unreliable
            && observer.OnlineSince != null
            && observer.LastStatusArrival is { } arrival
            && observer.StatusIntervalSeconds is { } interval
            && !ObserverReportManager.IsStale(now, arrival, interval)
        );

    private record Snapshot(Guid Id, long? SignedAt);

    private record Hearing(
        Guid NodeId,
        Guid ObserverId,
        Instant? LastStatusArrival,
        long? StatusIntervalSeconds,
        Instant? OnlineSince,
        bool Unreliable
    );
}
