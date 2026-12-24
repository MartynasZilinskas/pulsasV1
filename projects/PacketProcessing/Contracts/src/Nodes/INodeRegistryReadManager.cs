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
        short? AdvertPathPrefixWidth,
        bool ActsAsObserver,
        long? AdvertMetadataTimestamp
    )
    {
        public bool HasAcceptedAdvert => AdvertMetadataTimestamp.HasValue;
    }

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

    /// <summary>
    /// Nodes whose complete public key equals one of <paramref name="publicKeys"/> and whose
    /// registry identity carries metadata accepted from a signature-verified advert. A node
    /// without accepted advert metadata has nothing advertised to show and is omitted.
    /// </summary>
    Task<ImmutableArray<RegistryNode>> ReadAdvertNodesByPublicKeysAsync(
        IReadOnlyList<byte[]> publicKeys,
        CancellationToken cancellationToken
    );
}
