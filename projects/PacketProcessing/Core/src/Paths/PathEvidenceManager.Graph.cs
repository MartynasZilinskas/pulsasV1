using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.Persistence;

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
        var arrivals = ReceptionPredicates.Apply(db.EligibleReceptions, [], [], [], from, to);
        var hopArrivals = arrivals.Where(r => r.Packet!.PathPrefixWidth >= policy.MinimumBytes);
        var (restricted, unique) = await PrefixesAsync(db, cancellationToken);
        var forwarding = await (
            from h in Hops(db, restricted)
            join r in hopArrivals on h.ReceptionId equals r.Id
            select h.NodeId
        )
            .Distinct()
            .ToHashSetAsync(cancellationToken);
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
        var edges = new HashSet<(Guid From, Guid To)>();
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
        await transaction.CommitAsync(cancellationToken);
        return (
            new(
                [.. edges],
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
                edges.Add((source, destination));
            }
        }
    }
}
