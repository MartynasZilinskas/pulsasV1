using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

public record PageInfo(
    bool HasNextPage,
    bool HasPreviousPage,
    [property: GraphQLType(typeof(CursorType))] string? StartCursor,
    [property: GraphQLType(typeof(CursorType))] string? EndCursor
);

public record MeshPacketReceptionConnection(
    ImmutableArray<MeshPacketReceptionEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketReceptionEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshPacketReception Node
);

[GraphQLName("MeshObserverConnection")]
public record ObserverConnection(ImmutableArray<ObserverEdge> Edges, PageInfo PageInfo);

[GraphQLName("MeshObserverEdge")]
public record ObserverEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    Observer Node
);

public record RegionConnection(ImmutableArray<RegionEdge> Edges, PageInfo PageInfo);

public record RegionEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    Region Node
);

[GraphQLName("MeshObserver")]
public class Observer(ObserverRow row, Instant now)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;

    public string PublicKey => Convert.ToHexStringLower(row.PublicKey);
    public string? Name => row.Name;
    public string? FirmwareVersion => row.FirmwareVersion;
    public string? HardwareModel => row.HardwareModel;
    public string? ClientVersion => row.ClientVersion;
    public Instant ModifiedAt => row.ModifiedAt;
    public Instant? LastOnlineAt => row.LastOnlineAt;
    public bool Online => Status == MeshObserverStatus.Online;

    [GraphQLDescription(
        "Latest reported presence. An online report expires after one minute; packet traffic alone is not presence."
    )]
    public MeshObserverStatus Status => ObserverPresence.Status(row, now);

    public Instant? LastStatusAt => row.LastStatusAt;

    [GraphQLDescription(
        "Seconds since the first consecutive accepted online report, null unless currently online. Not device boot time."
    )]
    public long? UptimeSeconds => ObserverPresence.UptimeSeconds(row, now);

    [GraphQLDescription(
        "Seconds since boot in the last valid device report, independent of connectivity."
    )]
    public long? DeviceUptimeSeconds => row.DeviceUptimeSeconds;

    [GraphQLDescription("Region of the latest status topic, null without a status report.")]
    public string? RegionCode => row.StatusRegionCode;

    [Cost(100)]
    [GraphQLDescription(
        "Stored receptions by server arrival, including the preceding hour [now - 1h, now)."
    )]
    public async Task<MeshObserverPacketStats> GetPacketStatsAsync(
        ObserverPacketStatsByIdDataLoader stats,
        CancellationToken cancellationToken
    ) => await stats.LoadAsync(Id, cancellationToken) ?? new(0, 0, null, null);

    [Cost(10)]
    [GraphQLDescription(
        "Registered node with this observer's complete public key and accepted metadata from a verified advert, or null when unmatched."
    )]
    public Task<MeshNode?> GetMatchingNodeAsync(
        MeshNodeByPublicKeyDataLoader nodes,
        CancellationToken cancellationToken
    ) => nodes.LoadAsync(PublicKey, cancellationToken);

    internal static Observer From(ObserverRow row, Instant now) => new(row, now);

    internal static Instant Cutoff(Instant now) => ObserverPresence.Cutoff(now);
}

public record Broker([property: GraphQLType(typeof(NonNullType<IdType>))] Guid Id, string Name);

public record Region(
    [property: GraphQLType(typeof(NonNullType<IdType>))] Guid Id,
    string Code,
    string? Name,
    string CountryCode
)
{
    internal static Region From(RegionRow row) => new(row.Id, row.Code, row.Name, row.CountryCode);
}

public record MeshPacketReceptionHistogram(
    Instant From,
    Instant To,
    long BucketWidthSeconds,
    bool IsSnapshot,
    [property: GraphQLType(typeof(CursorType))] string? NextRefreshCursor,
    [property: ListSize(AssumedSize = 120)]
        ImmutableArray<MeshPacketReceptionHistogramBucket> Buckets
)
{
    [GraphQLDescription(
        "Bucket width for legacy clients. Use bucketWidthSeconds for very large historical ranges."
    )]
    public int IntervalSeconds =>
        BucketWidthSeconds <= int.MaxValue
            ? (int)BucketWidthSeconds
            : throw ReceptionBrowserCursor.Error(
                "HISTOGRAM_INTERVAL_OVERFLOW",
                "Use bucketWidthSeconds for this range."
            );

    [GraphQLDescription(
        "Server sample time for rolling Packets windows; null for historical and legacy reads."
    )]
    public Instant? SampledAt { get; init; }
}

public record MeshPacketReceptionHistogramBucket(
    Instant From,
    Instant To,
    long Count,
    [property: ListSize(AssumedSize = 17)] ImmutableArray<MeshPacketReceptionTypeCount> PacketTypes
);

public record MeshPacketReceptionTypeCount(LegacyPacketType? PacketType, long Count);

[GraphQLName("MeshPacketType")]
public enum LegacyPacketType
{
    Request,
    Response,
    Text,
    Ack,
    Advert,
    GroupText,
    GroupData,
    AnonymousRequest,
    Path,
    Trace,
    Multipart,
    Control,

    [GraphQLName("RESERVED12")]
    Reserved12,

    [GraphQLName("RESERVED13")]
    Reserved13,

    [GraphQLName("RESERVED14")]
    Reserved14,
    RawCustom,
}
