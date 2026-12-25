using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager
{
    public async Task<long> RevisionAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await RevisionAsync(db, cancellationToken);
    }

    private static Task<long> RevisionAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    ) =>
        db.Set<IdentityGate>()
            .Where(g => g.Id == 1)
            .Select(g => g.TopologyRevision)
            .SingleAsync(cancellationToken);

    public async Task<(DirectedGraph Graph, long Revision)> ReadGraphAsync(
        Instant from,
        Instant to,
        NodeLifecyclePolicy lifecycle,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var revision = await RevisionAsync(db, cancellationToken);
        var lower = ReceptionPredicates.StoredBoundary(from);
        var upper = ReceptionPredicates.StoredBoundary(to);
        var minimum = policy.MinimumBytes;
        var (restricted, unique) = await PrefixesAsync(db, minimum, cancellationToken);
        var covered = await TrafficCoverage
            .LinkHours(db, lower, upper, minimum)
            .ToListAsync(cancellationToken);
        var forwarding = new HashSet<Guid>();
        var edges = new HashSet<(Guid From, Guid To)>();
        if (covered.Count > 0)
        {
            var starts = covered.ToArray();
            var listeners = await ListenersAsync(db, cancellationToken);
            forwarding.UnionWith(
                await db
                    .RelayTrafficHours.Where(row =>
                        starts.Contains(row.Start) && !restricted.Contains(row.NodeId)
                    )
                    .Select(row => row.NodeId)
                    .Distinct()
                    .ToArrayAsync(cancellationToken)
            );
            var directions = await db
                .LinkTrafficHours.AsNoTracking()
                .Where(row => starts.Contains(row.Start))
                .Select(row => new
                {
                    row.FromNodeId,
                    row.ToNodeId,
                    row.ListenerId,
                    row.Evidence,
                    row.FirstHopPrefix,
                })
                .Distinct()
                .ToArrayAsync(cancellationToken);
            foreach (var row in directions)
            {
                var direction = Resolve(
                    row.FromNodeId,
                    row.ToNodeId,
                    row.ListenerId,
                    row.Evidence,
                    row.FirstHopPrefix,
                    restricted,
                    unique,
                    listeners
                );
                if (direction is { To: { } target } resolved && resolved.From != target)
                {
                    edges.Add((resolved.From, target));
                }
            }
        }
        await ReadRawRangesAsync(
            db,
            lower,
            upper,
            covered,
            range =>
                AddRawGraphAsync(
                    db,
                    range,
                    restricted,
                    unique,
                    minimum,
                    edges,
                    forwarding,
                    cancellationToken
                ),
            cancellationToken
        );
        var catalogue = await db
            .MeshNodes.Where(n => !restricted.Contains(n.Id))
            .Select(n => new
            {
                n.Id,
                n.Role,
                n.AdvertMetadataTimestamp,
                Observer = db.Observers.Any(o => o.PublicKey == n.PublicKey),
            })
            .ToArrayAsync(cancellationToken);
        var active = catalogue
            .Where(n =>
                forwarding.Contains(n.Id)
                || lifecycle
                    .Evaluate(n.Role, n.AdvertMetadataTimestamp, n.Observer, to)
                    .Match(
                        none: () => true,
                        some: value => value.State == NodeLifecycleState.Active
                    )
            )
            .ToDictionary(n => n.Id, n => n.Role);
        var supported = new HashSet<(Guid From, Guid To)>();
        foreach (var (source, destination) in edges)
        {
            Add(source, destination);
        }
        await transaction.CommitAsync(cancellationToken);
        return (
            new(
                [.. supported],
                [.. active.Where(n => n.Value == NodeRole.Repeater).Select(n => n.Key)]
            ),
            revision
        );

        void Add(Guid source, Guid destination)
        {
            if (
                source != destination
                && active.ContainsKey(source)
                && active.ContainsKey(destination)
            )
            {
                supported.Add((source, destination));
            }
        }
    }

    private static async Task AddRawGraphAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        HashSet<Guid> restricted,
        Dictionary<string, Guid> unique,
        int minimum,
        HashSet<(Guid From, Guid To)> edges,
        HashSet<Guid> forwarding,
        CancellationToken cancellationToken
    )
    {
        var hopArrivals = arrivals.Where(r => r.Packet!.PathPrefixWidth >= minimum);
        forwarding.UnionWith(
            await (
                from h in Hops(db, restricted)
                join r in hopArrivals on h.ReceptionId equals r.Id
                select h.NodeId
            )
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        var adverts = Adverts(db, arrivals, restricted)
            .Select(a => new
            {
                a.From,
                a.Receiver,
                a.Prefix,
            })
            .Distinct();
        await foreach (
            var advert in adverts.AsAsyncEnumerable().WithCancellation(cancellationToken)
        )
        {
            if (advert.Prefix == null && advert.Receiver is { } receiver)
            {
                Add(advert.From, receiver);
            }
            else if (
                advert.Prefix != null
                && unique.TryGetValue(Convert.ToHexStringLower(advert.Prefix), out var first)
            )
            {
                Add(advert.From, first);
            }
        }
        var adjacent = Adjacent(db, hopArrivals, restricted)
            .Select(a => new { a.From, a.To })
            .Distinct();
        await foreach (var edge in adjacent.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            Add(edge.From, edge.To);
        }

        void Add(Guid source, Guid destination)
        {
            if (source != destination)
            {
                edges.Add((source, destination));
            }
        }
    }
}
