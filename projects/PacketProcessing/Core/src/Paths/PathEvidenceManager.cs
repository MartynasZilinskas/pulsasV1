using System.Collections.Immutable;
using System.Data;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager(
    IDbContextFactory<TrackingDbContext> factory,
    HopPrefixPolicy policy
) : IPathEvidenceManager
{
    private static async Task<ILookup<string, Guid>> CatalogueAsync(
        TrackingDbContext db,
        int minimum,
        CancellationToken cancellationToken
    )
    {
        var repeaters = await db
            .MeshNodes.Where(n => n.Role == NodeRole.Repeater)
            .Select(n => new { n.Id, n.PublicKey })
            .ToArrayAsync(cancellationToken);
        return (
            from node in repeaters
            from width in Enumerable.Range(minimum, 4 - minimum)
            select (Prefix: Convert.ToHexStringLower(node.PublicKey.AsSpan(0, width)), node.Id)
        ).ToLookup(pair => pair.Prefix, pair => pair.Id, StringComparer.Ordinal);
    }

    internal record Direction(Guid From, Guid? To, Guid? Listener, Evidence Kind);

    private record Hearing(Guid Reception, Guid Observer, Instant At, double? Snr, int? Rssi);

    public async Task<ImmutableArray<Link>> ReadNeighboursAsync(
        Neighbours selection,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var from = ReceptionPredicates.StoredBoundary(selection.From);
        var to = ReceptionPredicates.StoredBoundary(selection.To);
        var minimum = policy.MinimumBytes;
        var (restricted, unique) = await PrefixesAsync(db, minimum, cancellationToken);
        var links = new Dictionary<Direction, Accumulator>();
        var covered = await TrafficCoverage
            .LinkHours(db, from, to, minimum)
            .ToListAsync(cancellationToken);
        await MergeCoveredLinksAsync(
            db,
            covered,
            selection.NodeId,
            restricted,
            unique,
            links,
            cancellationToken
        );
        await ReadRawRangesAsync(
            db,
            from,
            to,
            covered,
            range =>
                AddRawLinksAsync(
                    db,
                    range,
                    selection.NodeId,
                    restricted,
                    unique,
                    links,
                    cancellationToken
                ),
            cancellationToken
        );
        await snapshot.CommitAsync(cancellationToken);
        return BuildLinks(links);
    }

    private async Task AddRawLinksAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        Guid node,
        HashSet<Guid> restricted,
        Dictionary<string, Guid> unique,
        Dictionary<Direction, Accumulator> links,
        CancellationToken cancellationToken
    )
    {
        var hopArrivals = arrivals.Where(r => r.Packet!.PathPrefixWidth >= policy.MinimumBytes);
        var incoming = unique
            .Where(kv => kv.Value == node)
            .Select(kv => Convert.FromHexString(kv.Key))
            .ToArray();
        var adverts = Adverts(db, arrivals, restricted)
            .Where(a =>
                a.From == node
                || (a.Prefix == null ? a.Receiver == node : incoming.Contains(a.Prefix))
            );
        await foreach (
            var advert in adverts.AsAsyncEnumerable().WithCancellation(cancellationToken)
        )
        {
            if (advert.Prefix is null)
            {
                Add(
                    new(advert.From, advert.Receiver, advert.Row.Observer, Evidence.DirectAdvert),
                    advert.Row
                );
            }
            else if (unique.TryGetValue(Convert.ToHexStringLower(advert.Prefix), out var first))
            {
                Add(new(advert.From, first, null, Evidence.AdvertFirstHop), advert.Row);
            }
        }
        var adjacent = AdjacentTo(db, hopArrivals, restricted, node);
        await foreach (var edge in adjacent.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            Add(new(edge.From, edge.To, null, Evidence.ConsecutiveHops), edge.Row);
        }

        void Add(Direction direction, Hearing row)
        {
            if (direction.From == direction.To)
            {
                return;
            }
            if (!links.TryGetValue(direction, out var accumulator))
            {
                links[direction] = accumulator = new();
            }
            accumulator.Record(row, direction.Kind == Evidence.DirectAdvert);
        }
    }

    private static IQueryable<MeshPacketReception> ExcludingCovered(
        TrackingDbContext db,
        Instant from,
        Instant to,
        List<Instant> covered
    )
    {
        var arrivals = ReceptionPredicates.Apply(db.EligibleReceptions, [], [], [], from, to);
        if (covered.Count == 0)
        {
            return arrivals;
        }
        var width = Duration.FromHours(1);
        var starts = covered.ToArray();
        return arrivals.Where(r =>
            !starts.Contains(ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
        );
    }

    private static Task<HashSet<Guid>> RestrictedAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    ) => db.RestrictedNodes.Select(n => n.Id).ToHashSetAsync(cancellationToken);

    internal static async Task<(HashSet<Guid>, Dictionary<string, Guid>)> PrefixesAsync(
        TrackingDbContext db,
        int minimum,
        CancellationToken cancellationToken
    )
    {
        var catalogue = await CatalogueAsync(db, minimum, cancellationToken);
        var restricted = await RestrictedAsync(db, cancellationToken);
        var unique = catalogue
            .Where(g => g.Count() == 1 && !restricted.Contains(g.Single()))
            .ToDictionary(g => g.Key, g => g.Single());
        return (restricted, unique);
    }

    private class AdvertEdge
    {
        public Guid From { get; init; }
        public Guid? Receiver { get; init; }
        public byte[]? Prefix { get; init; }
        public required Hearing Row { get; init; }
    }

    private class HopEdge
    {
        public Guid From { get; init; }
        public Guid To { get; init; }
        public required Hearing Row { get; init; }
    }

    private static IQueryable<AdvertEdge> Adverts(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        HashSet<Guid> restricted
    )
    {
        // An observation identifies a packet/observer pair, not every arrival of that pair.
        // Require independent admission and window membership for each supporting hearing.
        return from observation in db.NeighbourObservations
            join r in arrivals
                on new
                {
                    PacketId = (Guid?)observation.SourcePacketId,
                    observation.ObserverId,
                } equals new { r.PacketId, r.ObserverId }
            join assessment in db.ReceptionPathAssessments on r.Id equals assessment.ReceptionId
            join receiver in db.MeshNodes
                on r.Observer.PublicKey equals receiver.PublicKey
                into known
            from receiver in known.DefaultIfEmpty()
            where
                assessment.AdmitsNeighbourEvidence
                && !r.FirstHopInvalidated
                && !restricted.Contains(observation.AdvertiserNodeId)
                && r.Association != PacketAssociation.Unverified
            select new AdvertEdge
            {
                From = observation.AdvertiserNodeId,
                Receiver = (Guid?)receiver.Id,
                Prefix = observation.FirstHopPrefix,
                Row = new Hearing(r.Id, r.ObserverId, r.ArrivedAt, r.Signal.Snr, r.Signal.Rssi),
            };
    }

    // Restricted nodes come from this repeatable-read snapshot, so the filter is an
    // array parameter instead of an anti-join that estimates the hop table as one row.
    private static IQueryable<ResolvedHop> Hops(TrackingDbContext db, HashSet<Guid> restricted) =>
        db.ResolvedHops.Where(h => !restricted.Contains(h.NodeId));

    private static IQueryable<HopEdge> Adjacent(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        HashSet<Guid> restricted
    )
    {
        var hops = Hops(db, restricted);
        return from a in hops
            join b in hops on a.ReceptionId equals b.ReceptionId
            join r in arrivals on a.ReceptionId equals r.Id
            where b.Position == a.Position + 1 && a.NodeId != b.NodeId
            select new HopEdge
            {
                From = a.NodeId,
                To = b.NodeId,
                Row = new Hearing(r.Id, r.ObserverId, r.ArrivedAt, null, null),
            };
    }

    // Anchor on the selected node so each branch reads only that node's positions and
    // keeps the pair in position order: outbound is node then next, inbound is previous
    // then node. The client projection stays after the union.
    private static IQueryable<HopEdge> AdjacentTo(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        HashSet<Guid> restricted,
        Guid node
    )
    {
        var hops = Hops(db, restricted);
        var pairs = (
            from a in hops
            where a.NodeId == node
            join b in hops on a.ReceptionId equals b.ReceptionId
            join r in arrivals on a.ReceptionId equals r.Id
            where b.Position == a.Position + 1 && a.NodeId != b.NodeId
            select new
            {
                From = a.NodeId,
                To = b.NodeId,
                ReceptionId = r.Id,
                r.ObserverId,
                r.ArrivedAt,
            }
        ).Concat(
            from b in hops
            where b.NodeId == node
            join a in hops on b.ReceptionId equals a.ReceptionId
            join r in arrivals on b.ReceptionId equals r.Id
            where a.Position == b.Position - 1 && a.NodeId != b.NodeId
            select new
            {
                From = a.NodeId,
                To = b.NodeId,
                ReceptionId = r.Id,
                r.ObserverId,
                r.ArrivedAt,
            }
        );
        return pairs.Select(pair => new HopEdge
        {
            From = pair.From,
            To = pair.To,
            Row = new Hearing(pair.ReceptionId, pair.ObserverId, pair.ArrivedAt, null, null),
        });
    }

    private static ImmutableArray<Link> BuildLinks(Dictionary<Direction, Accumulator> links)
    {
        var directions = links.Keys.Select(k => (k.From, k.To)).ToHashSet();
        return
        [
            .. links
                .Select(pair =>
                    pair.Value.BuildLink(
                        pair.Key,
                        pair.Key.To is { } to && directions.Contains((to, pair.Key.From))
                    )
                )
                .OrderByDescending(l => l.LastAt)
                .ThenBy(l => l.FromId)
                .ThenBy(l => l.ToId.ToNullable())
                .ThenBy(l => l.ListenerId.ToNullable())
                .ThenBy(l => l.Evidence),
        ];
    }
}
