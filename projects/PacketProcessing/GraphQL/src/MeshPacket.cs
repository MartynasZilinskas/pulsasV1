using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

[UnionType(Name = "MeshPacketResult")]
public interface IPacketResult;

[GraphQLName("MeshPacketDecodeError")]
public record PacketDecodeError(string Message) : IPacketResult;

public record MeshPacket(
    [property: GraphQLType(typeof(NonNullType<IdType>))] Guid Id,
    string ShortHash,
    string PacketHash,
    RouteType RouteType,
    PathPrefixWidth PathPrefixWidth,
    [property: ListSize(AssumedSize = PacketCodec.MaximumPathLength)]
        IReadOnlyList<PacketPathHop>? PathHops,
    IPacketPayload? Payload,
    [property: GraphQLIgnore] Guid? ContentId,
    [property: GraphQLIgnore] PacketReceptionStats? Stats
) : IPacketResult, IMeshPacketByIdResult
{
    public string? ScopeName { get; init; }
    public string? DisplayAlias { get; init; }
    public string? UnresolvedScopeCode { get; init; }

    internal static string? PublicScopeName(PacketRow row) =>
        row.ResolvedScopeName is { } name && name.StartsWith('#') ? name : null;

    internal static string? UnresolvedCode(PacketRow row) =>
        PublicScopeName(row) is null
        && row.TransportCodes is [var first, var second, _, _]
        && (first != 0 || second != 0)
            ? Convert.ToHexString(row.TransportCodes.AsSpan(0, 2))
            : null;

    internal static IPacketResult From(PacketRow? row)
    {
        return row is not null
            ? FromStored(row)
            : new PacketDecodeError("No decoded packet is available for this reception.");
    }

    internal static MeshPacket FromStored(PacketRow row) =>
        new(
            row.Id,
            row.ShortHash,
            Convert.ToHexStringLower(row.PacketHash),
            row.RouteType,
            (PathPrefixWidth)row.PathPrefixWidth,
            row.PathPrefixes?.Select(prefix => new PacketPathHop(prefix)).ToImmutableArray(),
            PacketPayloadProjection.Read(row),
            row.ContentId,
            row.Stats
        )
        {
            DisplayAlias = row.DisplayAlias,
            ScopeName = PublicScopeName(row),
            UnresolvedScopeCode = UnresolvedCode(row),
        };
}

[GraphQLName("MeshPacketPathHop")]
public record PacketPathHop(string Prefix);

[GraphQLName("MeshPacketPathPrefixWidth")]
public enum PathPrefixWidth
{
    OneByte = 1,
    TwoBytes,
    ThreeBytes,
    Reserved,
}
