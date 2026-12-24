using System.Collections.Immutable;
using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Contracts.Nodes;

public interface INodeActivityManager
{
    record Activity(
        Guid Id,
        string? RegionCode,
        Instant? FirstSeenAt,
        Instant? LastReceivedAt,
        Instant? LastAdvertAt,
        ImmutableArray<RegionActivity> HeardIn,
        ImmutableArray<Neighbor> Neighbors
    );

    record RegionActivity(string RegionCode, Instant LastReceivedAt);

    record Neighbor(Guid Id, int Outgoing, int Incoming);

    record LastReception(string PublicKey, Instant ArrivedAt);

    Task<ImmutableArray<LastReception>> ReadLastReceptionsAsync(
        IReadOnlyList<string> publicKeys,
        CancellationToken cancellationToken
    );

    Task<ImmutableArray<Activity>> ReadActivityAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    );

    Task<ImmutableArray<ReadReceptionResult>> ReadAdvertReceptionsAsync(
        Guid id,
        int limit,
        Position? after,
        CancellationToken cancellationToken
    );
}
