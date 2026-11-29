using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using HotChocolate.Resolvers;
using Pulsas.PacketProcessing.Contracts.Chat;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;
using static Pulsas.PacketProcessing.GraphQL.ReceptionQuery;

namespace Pulsas.PacketProcessing.GraphQL;

[ObjectType<MeshChannelMessage>]
internal static partial class MeshChannelMessageNode
{
    [Cost(10)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public static async Task<MeshChannelMessageReceptionConnection> GetReceptionsAsync(
        [Parent(requires: nameof(MeshChannelMessage.Id))] MeshChannelMessage message,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        IResolverContext context,
        MeshChannelReceptionsByPageDataLoader pages,
        ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshChannelMessageReceptions";
        var scope = message.Id.ToString("D");
        var size = PageSize(first);
        var position = PositionOf(after, collection, scope, cursors);
        var page = new IMeshChannelReadManager.ReceptionPage(
            message.Id,
            size + 1,
            position?.Time,
            position?.Id,
            context.IsSelected("totalCount")
        );
        var result = await pages.LoadRequiredAsync(page, cancellationToken);
        var edges = result
            .Receptions.Take(size)
            .Select(reception => new MeshChannelMessageReceptionEdge(
                cursors.Encode(
                    new(collection, scope, reception.Id, Time: Format(reception.ArrivedAt))
                ),
                new MeshPacketReception(reception)
            ))
            .ToImmutableArray();
        return new(
            edges,
            Page(result.Receptions.Length, size, edges.Select(edge => edge.Cursor)),
            result.TotalCount.GetOrElse(0L)
        );
    }
}
