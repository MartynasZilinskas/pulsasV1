using System.Collections.Immutable;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.Persistence;
using Pulsas.Persistence.Nodes;
using static Pulsas.PacketProcessing.Contracts.Nodes.INodeRegistryReadManager;

namespace Pulsas.PacketProcessing.Core.Nodes;

public class NodeRegistryReadManager(IDbContextFactory<TrackingDbContext> database)
    : INodeRegistryReadManager
{
    private static Expression<Func<MeshNode, RegistryNode>> RegistryProjection(
        TrackingDbContext db
    ) =>
        node =>
            new(
                node.Id,
                Convert.ToHexStringLower(node.PublicKey),
                node.Name,
                node.Role,
                node.SourceType.ToString(),
                node.Location == null ? null : new NodeLocation(node.Location.Y, node.Location.X),
                node.LocationRegion == null ? null : node.LocationRegion.Code,
                node.LatestAdvertPacket == null ? null : node.LatestAdvertPacket.PathPrefixWidth,
                db.Observers.Any(observer => observer.PublicKey == node.PublicKey),
                node.AdvertMetadataTimestamp != null
            );

    public async Task<ImmutableArray<RegistryNode>> ReadPageAsync(
        Guid? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var nodes = db.MeshNodes.AsNoTracking();
        if (after is { } id)
        {
            nodes = nodes.Where(node => node.Id.CompareTo(id) > 0);
        }
        return
        [
            .. await nodes
                .OrderBy(node => node.Id)
                .Take(limit)
                .Select(RegistryProjection(db))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<RegistryNode>> ReadByIdsAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        return
        [
            .. await db
                .MeshNodes.AsNoTracking()
                .Where(node => keys.Contains(node.Id))
                .Select(RegistryProjection(db))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<RegistryNode>> ReadAdvertNodesByPublicKeysAsync(
        IReadOnlyList<byte[]> publicKeys,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var keys = publicKeys.ToArray();
        return
        [
            .. await db
                .MeshNodes.AsNoTracking()
                .Where(node =>
                    keys.Contains(node.PublicKey) && node.AdvertMetadataTimestamp != null
                )
                .Select(RegistryProjection(db))
                .ToArrayAsync(cancellationToken),
        ];
    }
}
