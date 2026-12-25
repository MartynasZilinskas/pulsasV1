using HotChocolate.CostAnalysis.Types;
using HotChocolate.Resolvers;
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
        IResolverContext context,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshChannelMessages";
        var scope = channel.Id.ToString("D");
        var page = new ForwardPage(first);
        var position = PositionOf(after, collection, scope, cursors);
        var key = new IMeshChannelReadManager.MessagePage(
            channel.Id,
            page.LookaheadLimit,
            position?.Time,
            position?.Id,
            context.Select("edges").Select("node").IsSelected("receptionCount")
        );
        var rows = await pages.LoadRequiredAsync(key, cancellationToken);
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.FirstArrivedAt))),
            (cursor, row) => new MeshChannelMessageEdge(cursor, new(row))
        );
        return new(edges, pageInfo);
    }
}
