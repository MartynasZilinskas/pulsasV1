using System.Collections.Immutable;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshChannelMessageReceptionConnection(
    ImmutableArray<MeshChannelMessageReceptionEdge> Edges,
    PageInfo PageInfo,
    [property: GraphQLType(typeof(NonNullType<LongType>))] long TotalCount
);

public record MeshChannelMessageReceptionEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshPacketReception Node
);
