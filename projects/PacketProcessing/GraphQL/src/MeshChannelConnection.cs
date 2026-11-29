using System.Collections.Immutable;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshChannelConnection(ImmutableArray<MeshChannelEdge> Edges, PageInfo PageInfo);

public record MeshChannelEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshChannel Node
);
