using System.Collections.Immutable;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.PacketProcessing.Contracts.Nodes;

public interface INodeRegistryReadManager
{
    record RegistryNode(
        Guid Id,
        string PublicKey,
        string? Name,
        NodeRole? Role,
        string SourceType,
        NodeLocation? Location,
        string? RegionCode,
        short? AdvertPathPrefixWidth
    );

    record NodeLocation(double Latitude, double Longitude);

    Task<ImmutableArray<RegistryNode>> ReadPageAsync(
        Guid? after,
        int limit,
        CancellationToken cancellationToken
    );

    Task<ImmutableArray<RegistryNode>> ReadByIdsAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    );
}
