using HotChocolate.CostAnalysis.Types;
using HotChocolate.Resolvers;
using Pulsas.PacketProcessing.Contracts.Chat;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;
using static Pulsas.PacketProcessing.GraphQL.ReceptionQuery;

namespace Pulsas.PacketProcessing.GraphQL;

[ObjectType<MeshChannelMessage>]
internal static partial class MeshChannelMessageNode
{
    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription("The single encoded wire payload represented by this channel message.")]
    public static Task<MeshPacketPayload> GetPacketPayloadAsync(
        [Parent(requires: nameof(MeshChannelMessage.PacketPayloadId))] MeshChannelMessage message,
        PayloadByIdDataLoader payloads,
        CancellationToken cancellationToken
    ) => payloads.LoadRequiredAsync(message.PacketPayloadId, cancellationToken);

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
        var page = new ForwardPage(first);
        var position = PositionOf(after, collection, scope, cursors);
        var key = new IMeshChannelReadManager.ReceptionPage(
            message.Id,
            page.LookaheadLimit,
            position?.Time,
            position?.Id,
            context.IsSelected("totalCount")
        );
        var result = await pages.LoadRequiredAsync(key, cancellationToken);
        var (edges, pageInfo) = page.Build(
            result.Receptions,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.ArrivedAt))),
            (cursor, row) => new MeshChannelMessageReceptionEdge(cursor, new(row))
        );
        return new(edges, pageInfo, result.TotalCount.GetOrElse(0L));
    }
}
