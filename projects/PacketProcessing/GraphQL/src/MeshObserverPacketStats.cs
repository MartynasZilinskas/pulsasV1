using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshObserverPacketStats(
    long PacketsLastHour,
    long TotalPackets,
    Instant? LastPacketAt,
    string? LastRegionCode
);

internal static class ObserverPacketStatsLoader
{
    [DataLoader]
    public static async Task<
        Dictionary<Guid, MeshObserverPacketStats>
    > GetObserverPacketStatsByIdAsync(
        IReadOnlyList<Guid> ids,
        IReceptionBrowserManager reads,
        IClock clock,
        CancellationToken cancellationToken
    ) =>
        (
            await reads.ReadObserverPacketStatsAsync(
                ids,
                clock.GetCurrentInstant(),
                cancellationToken
            )
        ).ToDictionary(
            row => row.ObserverId,
            row => new MeshObserverPacketStats(
                row.PacketsLastHour,
                row.TotalPackets,
                row.LastPacketAt,
                row.LastRegionCode
            )
        );
}
