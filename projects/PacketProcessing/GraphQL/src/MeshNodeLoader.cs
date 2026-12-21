using Pulsas.PacketProcessing.Contracts.Nodes;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class MeshNodeLoader
{
    [DataLoader]
    public static async Task<Dictionary<Guid, MeshNodeActivity>> GetNodeActivityByIdAsync(
        IReadOnlyList<Guid> ids,
        INodeActivityManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadActivityAsync(ids, cancellationToken)).ToDictionary(
            row => row.Id,
            row => new MeshNodeActivity(row)
        );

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

    [DataLoader]
    public static async Task<Dictionary<string, MeshNode>> GetMeshNodeByPublicKeyAsync(
        IReadOnlyList<string> publicKeys,
        INodeRegistryReadManager reads,
        CancellationToken cancellationToken
    ) =>
        (
            await reads.ReadAdvertNodesByPublicKeysAsync(
                [.. publicKeys.Select(Convert.FromHexString)],
                cancellationToken
            )
        ).ToDictionary(row => row.PublicKey, row => new MeshNode(row));
}
