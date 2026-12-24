using System.Collections.Immutable;
using System.Data;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager(
    IDbContextFactory<TrackingDbContext> factory,
    HopPrefixPolicy policy
) : IPathEvidenceManager
{
    private async Task<ILookup<string, Guid>> CatalogueAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    )
    {
        var repeaters = await db
            .MeshNodes.Where(n => n.Role == NodeRole.Repeater)
            .Select(n => new { n.Id, n.PublicKey })
            .ToArrayAsync(cancellationToken);
        return (
            from node in repeaters
            from width in Enumerable.Range(policy.MinimumBytes, 4 - policy.MinimumBytes)
            select (Prefix: Convert.ToHexStringLower(node.PublicKey.AsSpan(0, width)), node.Id)
        ).ToLookup(pair => pair.Prefix, pair => pair.Id, StringComparer.Ordinal);
    }

    private record Direction(Guid From, Guid? To, Guid? Listener, Evidence Kind);

    private record Hearing(
        Guid Reception,
        Guid Payload,
        Guid Observer,
        Instant At,
        double? Snr,
        int? Rssi
    );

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
        var arrivals = ReceptionPredicates.Apply(
            db.EligibleReceptions,
            [],
            [],
            [],
            selection.From,
            selection.To
        );
        var node = selection.NodeId;
        var (restricted, unique) = await PrefixesAsync(db, cancellationToken);
        var incoming = unique
            .Where(kv => kv.Value == node)
            .Select(kv => Convert.FromHexString(kv.Key))
            .ToArray();
        var links = new Dictionary<Direction, Support>();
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
        var adjacent = Adjacent(db, arrivals).Where(a => a.From == node || a.To == node);
        await foreach (var edge in adjacent.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            Add(new(edge.From, edge.To, null, Evidence.ConsecutiveHops), edge.Row);
        }
        await snapshot.CommitAsync(cancellationToken);
        return BuildLinks(links);

        void Add(Direction direction, Hearing row)
        {
            if (direction.From == direction.To)
            {
                return;
            }
            if (!links.TryGetValue(direction, out var support))
            {
                links[direction] = support = new();
            }
            support.Record(row, direction.Kind == Evidence.DirectAdvert);
        }
    }

    private async Task<(HashSet<Guid>, Dictionary<string, Guid>)> PrefixesAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    )
    {
        var catalogue = await CatalogueAsync(db, cancellationToken);
        var restricted = await db
            .RestrictedNodes.Select(n => n.Id)
            .ToHashSetAsync(cancellationToken);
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
                Row = new Hearing(
                    r.Id,
                    r.Packet!.ContentId,
                    r.ObserverId,
                    r.ArrivedAt,
                    r.Signal.Snr,
                    r.Signal.Rssi
                ),
            };
    }

    private IQueryable<HopEdge> Adjacent(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals
    )
    {
        var hops = ResolvedHopManager.Active(db, policy);
        return from a in hops
            join b in hops on a.ReceptionId equals b.ReceptionId
            join r in arrivals on a.ReceptionId equals r.Id
            where b.Position == a.Position + 1 && a.NodeId != b.NodeId
            select new HopEdge
            {
                From = a.NodeId,
                To = b.NodeId,
                Row = new Hearing(r.Id, r.Packet!.ContentId, r.ObserverId, r.ArrivedAt, null, null),
            };
    }

    private static ImmutableArray<Link> BuildLinks(Dictionary<Direction, Support> links)
    {
        var directions = links.Keys.Select(k => (k.From, k.To)).ToHashSet();
        return
        [
            .. links
                .Select(pair =>
                    pair.Value.Build(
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

    private class Support
    {
        private readonly HashSet<Guid> receptions = [];
        private readonly HashSet<Guid> payloads = [];
        private readonly HashSet<Guid> observers = [];
        private Instant first = Instant.MaxValue;
        private Instant last = Instant.MinValue;
        private double snr,
            rssi;
        private long snrCount,
            rssiCount;

        public void Record(Hearing row, bool direct)
        {
            if (!receptions.Add(row.Reception))
            {
                return;
            }

            payloads.Add(row.Payload);
            observers.Add(row.Observer);
            first = Instant.Min(first, row.At);
            last = Instant.Max(last, row.At);
            if (direct && row.Snr is { } noise)
            {
                snr += noise;
                snrCount++;
            }
            if (direct && row.Rssi is { } strength)
            {
                rssi += strength;
                rssiCount++;
            }
        }

        public Link Build(Direction key, bool reciprocal) =>
            new(
                key.From,
                Option.FromNullable(key.To),
                Option.FromNullable(key.Listener),
                key.Kind,
                first,
                last,
                payloads.Count,
                observers.Count,
                receptions.Count,
                snrCount == 0 ? Option<double>.None : snr / snrCount,
                rssiCount == 0 ? Option<double>.None : rssi / rssiCount,
                snrCount,
                rssiCount,
                reciprocal
            );
    }
}
