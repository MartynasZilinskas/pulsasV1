using Pulsas.PacketProcessing.Contracts.Nodes;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class MeshNodeLoader
{
    [DataLoader]
    public static async Task<Dictionary<Guid, MeshNode>> GetMeshNodeByIdAsync(
        IReadOnlyList<Guid> ids,
        INodeRegistryReadManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadByIdsAsync(ids, cancellationToken)).ToDictionary(
            row => row.Id,
            row => new MeshNode(row)
        );
}
