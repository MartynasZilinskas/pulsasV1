using NodaTime;
using Pulsas.PacketProcessing.Contracts.Chat;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshChannelMessage(IMeshChannelReadManager.MessageRow row)
    : IMeshChannelMessageByIdResult
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public string Text => row.Text;
    public string? ClaimedSenderName => row.ClaimedSenderName;
    public Instant SentAt => row.SentAt;

    [GraphQLIgnore]
    public Guid FirstPacketId => row.FirstPacketId;

    [GraphQLIgnore]
    public Guid PacketPayloadId => row.PacketPayloadId;

    [GraphQLIgnore]
    public Guid ChannelId => row.ChannelId;
    public Instant FirstArrivedAt => row.FirstArrivedAt;
    public Instant LastArrivedAt => row.LastArrivedAt;
    public long ReceptionCount => row.ReceptionCount;

    public Task<MeshChannel?> GetChannelAsync(
        MeshChannelByIdDataLoader channels,
        CancellationToken cancellationToken
    ) => channels.LoadAsync(ChannelId, cancellationToken);

    public async Task<MeshPacket> GetFirstPacketAsync(
        PacketByIdDataLoader packets,
        CancellationToken cancellationToken
    ) =>
        await packets.LoadAsync(row.FirstPacketId, cancellationToken)
        ?? throw new InvalidOperationException("A linked message packet was not found.");
}
