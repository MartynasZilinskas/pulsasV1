using System.Collections.Immutable;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class MeshPacketGroupEvidenceLoaders
{
    // Independent signed seeks have distinct filters, scopes and ordering. The gateway
    // cost limit bounds the number of selected-group pages per operation.
    [DataLoader]
    public static Task<Dictionary<EvidencePage, ImmutableArray<PathRow>>> GetGroupPathsAsync(
        IReadOnlyList<EvidencePage> keys,
        IMeshPacketGroupReadManager reads,
        CancellationToken cancellationToken
    ) => ReadAsync(keys, reads.ReadPathsAsync, cancellationToken);

    [DataLoader]
    public static Task<Dictionary<EvidencePage, ImmutableArray<RegionCount>>> GetGroupRegionsAsync(
        IReadOnlyList<EvidencePage> keys,
        IMeshPacketGroupReadManager reads,
        CancellationToken cancellationToken
    ) => ReadAsync(keys, reads.ReadRegionsAsync, cancellationToken);

    [DataLoader]
    public static Task<
        Dictionary<EvidencePage, ImmutableArray<ObserverCount>>
    > GetGroupObserversAsync(
        IReadOnlyList<EvidencePage> keys,
        IMeshPacketGroupReadManager reads,
        CancellationToken cancellationToken
    ) => ReadAsync(keys, reads.ReadObserversAsync, cancellationToken);

    [DataLoader]
    public static Task<
        Dictionary<EvidencePage, ImmutableArray<ReceptionEvidence>>
    > GetGroupReceptionsAsync(
        IReadOnlyList<EvidencePage> keys,
        IMeshPacketGroupReadManager reads,
        CancellationToken cancellationToken
    ) => ReadAsync(keys, reads.ReadReceptionsAsync, cancellationToken);

    private static async Task<Dictionary<EvidencePage, ImmutableArray<T>>> ReadAsync<T>(
        IReadOnlyList<EvidencePage> keys,
        Func<EvidencePage, CancellationToken, Task<ImmutableArray<T>>> read,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<EvidencePage, ImmutableArray<T>>();
        foreach (var key in keys)
        {
            result[key] = await read(key, cancellationToken);
        }
        return result;
    }
}
