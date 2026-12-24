using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Packets;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IReceptionBrowserManager
{
    Task<ReceptionHistoryPage> ReadReceptionsAsync(
        ReceptionFilter filter,
        int limit,
        Position? boundary,
        bool backward,
        Guid? aroundReceptionId,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ObserverRow>> ReadObserversAsync(
        string? name,
        Instant? onlineAfter,
        bool? online,
        int limit,
        Position? after,
        CancellationToken cancellationToken
    );

    Task<ImmutableArray<ObserverRow>> ReadObserversByPublicKeysAsync(
        IReadOnlyList<byte[]> publicKeys,
        CancellationToken cancellationToken
    );

    record ObserverPacketStats(
        Guid ObserverId,
        long PacketsLastHour,
        long TotalPackets,
        Instant LastPacketAt,
        string LastRegionCode
    );

    Task<ImmutableArray<ObserverPacketStats>> ReadObserverPacketStatsAsync(
        IReadOnlyList<Guid> ids,
        Instant now,
        CancellationToken cancellationToken
    );

    Task<ImmutableArray<RegionRow>> ReadRegionsAsync(
        int limit,
        string? afterCode,
        CancellationToken cancellationToken
    );
    Task<string?> ReadRegionCodeAsync(Guid regionId, CancellationToken cancellationToken);
    Task<ImmutableArray<HistogramCount>> ReadHistogramAsync(
        ReceptionFilter filter,
        Instant from,
        Instant to,
        long intervalSeconds,
        CancellationToken cancellationToken
    );

    public record Position(Instant Time, Guid Id);

    public record ReceptionHistoryPage(
        ImmutableArray<ReadReceptionResult> Rows,
        bool HasOppositePage
    );

    public record ReceptionFilter(
        ImmutableArray<Guid> ObserverIds,
        ImmutableArray<string> RegionCodes,
        ImmutableArray<PacketType> PacketTypes,
        Instant? ArrivedFrom,
        Instant? ArrivedTo
    )
    {
        public PacketSearch? Search { get; init; }
        public ForwardingFilter? Forwarding { get; init; }
    }

    public enum ForwardingKind
    {
        All,
        NonAdvert,
        Advert,
    }

    public record ForwardingFilter(Guid NodeId, ForwardingKind Kind, string? ScopeKey);

    public record PacketSearch(string Term);

    public record HistogramCount(Instant Bucket, short? Type, long Count);
}
