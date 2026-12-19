using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using Pulsas.PacketProcessing.Contracts.Nodes;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(12001)]
    public Task<MeshNodeActivity?> GetMeshNodeActivityAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        NodeActivityByIdDataLoader activity,
        CancellationToken cancellationToken
    ) => activity.LoadAsync(LookupId(id, "Expected a node UUID."), cancellationToken);

    [Cost(9001)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketReceptionConnection> GetMeshNodeAdvertReceptionsAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] INodeActivityManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshNodeAdvertReceptions";
        var nodeId = LookupId(id, "Expected a node UUID.");
        var scope = nodeId.ToString("D");
        var page = new ForwardPage(first);
        var rows = await reads.ReadAdvertReceptionsAsync(
            nodeId,
            page.LookaheadLimit,
            PositionOf(after, collection, scope, cursors),
            cancellationToken
        );
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.ArrivedAt))),
            (cursor, row) => new MeshPacketReceptionEdge(cursor, new(row))
        );
        return new(edges, pageInfo);
    }

    [Cost(10)]
    public Task<MeshNode?> GetMeshNodeByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        MeshNodeByIdDataLoader nodes,
        CancellationToken cancellationToken
    ) => nodes.LoadAsync(LookupId(id, "Expected a node UUID."), cancellationToken);

    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshNodeConnection> GetMeshNodesAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] INodeRegistryReadManager reads,
        CancellationToken cancellationToken
    )
    {
        const string prefix = "nodes:";
        var page = new ForwardPage(first);
        // An arbitrary UUID is only a seek position on a public registry. Unlike the
        // filter-scoped cursors, this one needs no signing key.
        Guid? afterId =
            after is null ? null
            : after.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(after.AsSpan(prefix.Length), "N", out var id)
                ? id
            : throw ReceptionBrowserCursor.InvalidCursor();
        var rows = await reads.ReadPageAsync(afterId, page.LookaheadLimit, cancellationToken);
        var (edges, pageInfo) = page.Build(
            rows,
            row => $"{prefix}{row.Id:N}",
            (cursor, row) => new MeshNodeEdge(cursor, new MeshNode(row))
        );
        return new(edges, pageInfo);
    }
}

public record MeshNodeConnection(ImmutableArray<MeshNodeEdge> Edges, PageInfo PageInfo);

public record MeshNodeEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshNode Node
);
