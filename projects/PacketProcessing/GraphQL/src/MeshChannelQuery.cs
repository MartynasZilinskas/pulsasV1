using HotChocolate.CostAnalysis.Types;
using Pulsas.PacketProcessing.Contracts.Chat;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(5)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshChannelConnection> GetMeshChannelsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IMeshChannelReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshChannels";
        var page = new ForwardPage(first);
        Guid? afterId = after is null ? null : cursors.Decode(after, collection, "").Id;
        var rows = await reads.ReadChannelsAsync(page.LookaheadLimit, afterId, cancellationToken);
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, "", row.Id)),
            (cursor, row) => new MeshChannelEdge(cursor, new(row))
        );
        return new(edges, pageInfo);
    }

    [Cost(10)]
    public async Task<IMeshChannelByIdResult?> GetMeshChannelByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        MeshChannelByIdDataLoader channels,
        CancellationToken cancellationToken
    )
    {
        var channelId = LookupId(id, "Expected a channel UUID.");
        var channel = await channels.LoadAsync(channelId, cancellationToken);
        return channel is null ? new MeshChannelNotFoundError() : channel;
    }

    [Cost(10)]
    public async Task<IMeshChannelMessageByIdResult?> GetMeshChannelMessageByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        MeshChannelMessageByIdDataLoader messages,
        CancellationToken cancellationToken
    )
    {
        var messageId = LookupId(id, "Expected a channel message UUID.");
        var message = await messages.LoadAsync(messageId, cancellationToken);
        return message is null ? new MeshChannelMessageNotFoundError() : message;
    }
}

[UnionType("MeshChannelByIdResult")]
public interface IMeshChannelByIdResult;

public record MeshChannelNotFoundError(string Message = "The public channel was not found.")
    : IMeshChannelByIdResult;

[UnionType("MeshChannelMessageByIdResult")]
public interface IMeshChannelMessageByIdResult;

public record MeshChannelMessageNotFoundError(
    string Message = "The public channel message was not found."
) : IMeshChannelMessageByIdResult;
