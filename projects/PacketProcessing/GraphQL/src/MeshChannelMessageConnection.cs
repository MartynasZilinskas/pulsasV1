using System.Collections.Immutable;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshChannelMessageConnection(
    ImmutableArray<MeshChannelMessageEdge> Edges,
    PageInfo PageInfo
);

public record MeshChannelMessageEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshChannelMessage Node
);
