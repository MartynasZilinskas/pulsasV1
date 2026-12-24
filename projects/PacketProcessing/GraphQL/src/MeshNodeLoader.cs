using NodaTime;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Nodes.INodeActivityManager;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class MeshNodeLoader
{
    [DataLoader]
    public static async Task<Dictionary<string, Observer>> GetObserverByPublicKeyAsync(
        IReadOnlyList<string> publicKeys,
        IReceptionBrowserManager reads,
        IClock clock,
        CancellationToken cancellationToken
    )
    {
        var rows = await reads.ReadObserversByPublicKeysAsync(
            [.. publicKeys.Select(Convert.FromHexString)],
            cancellationToken
        );
        var now = clock.GetCurrentInstant();
        return rows.ToDictionary(
            row => Convert.ToHexStringLower(row.PublicKey),
            row => Observer.From(row, now)
        );
    }

    [DataLoader]
    public static async Task<Dictionary<string, LastReception>> GetLastReceptionByPublicKeyAsync(
        IReadOnlyList<string> publicKeys,
        INodeActivityManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadLastReceptionsAsync(publicKeys, cancellationToken)).ToDictionary(row =>
            row.PublicKey
        );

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
