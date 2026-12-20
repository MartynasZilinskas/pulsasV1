using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;

namespace Pulsas.PacketProcessing.GraphQL;

[UnionType(Name = "MeshPacketGroupRow")]
public interface IMeshPacketGroupRow;

[UnionType(Name = "MeshPacketGroupByIdResult")]
public interface IMeshPacketGroupByIdResult;

public record MeshPacketGroupNotFoundError : IMeshPacketGroupByIdResult
{
    public string Message => "No visible packet group matches that ID and selection.";
}

public record MeshPacketGroupConnection(
    ImmutableArray<MeshPacketGroupEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketGroupEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    IMeshPacketGroupRow Node
);

public enum MeshPacketEvidenceScope
{
    Matching,
    Full,
}

public class MeshPacketGroup(
    Guid id,
    ReceptionFilter filter,
    string fingerprint,
    HistoryRow? history = null
) : IMeshPacketGroupRow, IMeshPacketGroupByIdResult
{
    private HistoryRow Row =>
        history ?? throw new InvalidOperationException("Group history was not requested.");
    private PacketRow Packet => Row.First.Details!.Packet!;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => id;
    public string DisplayAlias =>
        Row.DisplayAlias ?? throw new InvalidOperationException("Group code was not issued.");
    public LegacyPacketType PayloadType => (LegacyPacketType)Packet.Type;
    public int PayloadVersion => Packet.PayloadVersion;
    public IPacketPayload? Payload => PacketPayloadProjection.Read(Packet);

    [GraphQLDescription("Public transport scope of the first matching reception's packet.")]
    public string? ScopeName => MeshPacket.PublicScopeName(Packet);

    [GraphQLDescription(
        "Unresolved transport scope code of the first matching reception's packet."
    )]
    public string? UnresolvedScopeCode => MeshPacket.UnresolvedCode(Packet);

    public MeshPacketGroupSummary GetSummary(
        MeshPacketEvidenceScope scope = MeshPacketEvidenceScope.Matching
    ) => new(scope == MeshPacketEvidenceScope.Full ? Row.Full! : Row.Matching!);

    public MeshPacketGroupEvidence GetEvidence(
        MeshPacketEvidenceScope scope = MeshPacketEvidenceScope.Matching
    ) => new(Id, filter, fingerprint, scope);
}

public class MeshPacketGroupSummary(Summary summary)
{
    public Instant FirstArrivedAt => summary.FirstArrivedAt;
    public Instant LastArrivedAt => summary.LastArrivedAt;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid FirstReceptionId => summary.FirstReceptionId;
    public long ReceptionCount => summary.ReceptionCount;
    public long PathCount => summary.PathCount;
    public long UnknownPathReceptionCount => summary.UnknownPathReceptionCount;
    public long PossibleRepeatCount => summary.PossibleRepeatCount;
    public long ObserverCount => summary.ObserverCount;

    public Observer? GetSingleObserver([Service] IClock clock) =>
        summary.SingleObserver is { } observer
            ? Observer.From(observer, clock.GetCurrentInstant())
            : null;

    public long RegionCount => summary.RegionCount;

    [ListSize(AssumedSize = 2)]
    public ImmutableArray<string> FirstRegionCodes => summary.FirstRegionCodes;

    [ListSize(AssumedSize = 4)]
    public ImmutableArray<RouteType> RouteTypes => summary.RouteTypes;
}
