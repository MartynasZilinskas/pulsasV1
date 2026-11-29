namespace Pulsas.PacketProcessing.GraphQL;

[ObjectType<GroupTextPayload>]
public static partial class GroupTextPayloadNode
{
    public static Task<MeshChannelMessage?> GetChatMessageAsync(
        [Parent(requires: nameof(GroupTextPayload.ChatMessageId))] GroupTextPayload payload,
        MeshChannelMessageByIdDataLoader messages,
        CancellationToken cancellationToken
    ) =>
        payload.ChatMessageId is { } id
            ? messages.LoadAsync(id, cancellationToken)
            : Task.FromResult<MeshChannelMessage?>(null);
}
