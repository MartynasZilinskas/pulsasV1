using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using Pulsas.PacketProcessing.Contracts.Chat;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;
using static Pulsas.PacketProcessing.GraphQL.ReceptionQuery;

namespace Pulsas.PacketProcessing.GraphQL;

[ObjectType<MeshChannel>]
internal static partial class MeshChannelNode
{
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    [Cost(10)]
    public static async Task<MeshChannelMessageConnection> GetMessagesAsync(
        [Parent(requires: nameof(MeshChannel.Id))] MeshChannel channel,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        MeshChannelMessagesByPageDataLoader pages,
        ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshChannelMessages";
        var scope = channel.Id.ToString("D");
        var size = PageSize(first);
        var position = PositionOf(after, collection, scope, cursors);
        var page = new IMeshChannelReadManager.MessagePage(
            channel.Id,
            size + 1,
            position?.Time,
            position?.Id
        );
        var rows = await pages.LoadRequiredAsync(page, cancellationToken);
        var edges = rows.Take(size)
            .Select(row => new MeshChannelMessageEdge(
                cursors.Encode(new(collection, scope, row.Id, Time: Format(row.FirstArrivedAt))),
                new(row)
            ))
            .ToImmutableArray();
        return new(edges, Page(rows.Length, size, edges.Select(edge => edge.Cursor)));
    }
}
