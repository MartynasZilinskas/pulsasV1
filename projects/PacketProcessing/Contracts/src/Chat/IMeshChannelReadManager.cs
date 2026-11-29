using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Chat;

public interface IMeshChannelReadManager
{
    Task<ImmutableArray<ChannelRow>> ReadChannelsAsync(
        int limit,
        Guid? after,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ChannelRow>> ReadPublicChannelsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<MessageRow>> ReadPublicMessagesByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<MessageRow>> ReadLatestMessagesAsync(
        IReadOnlyList<Guid> channelIds,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<MessagePageRow>> ReadMessagesAsync(
        IReadOnlyList<MessagePage> pages,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ReceptionPageSliceRow>> ReadReceptionsAsync(
        IReadOnlyList<ReceptionPage> pages,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ReceptionCountRow>> ReadReceptionCountsAsync(
        IReadOnlyList<Guid> messageIds,
        CancellationToken cancellationToken
    );

    public record ChannelRow(Guid Id, string Name, ChannelKind Kind);

    public record MessageRow(
        Guid Id,
        Guid ChannelId,
        string Text,
        string? ClaimedSenderName,
        Instant SentAt,
        Guid FirstPacketId,
        Instant FirstArrivedAt,
        Instant LastArrivedAt
    );

    public record MessagePage(Guid ChannelId, int Limit, Instant? AfterTime, Guid? AfterId);

    public record MessagePageRow(int PageIndex, MessageRow Message);

    public record ReceptionPage(Guid MessageId, int Limit, Instant? AfterTime, Guid? AfterId);

    public record ReceptionPageSliceRow(int PageIndex, Guid Id, Instant ArrivedAt);

    public record ReceptionCountRow(Guid MessageId, long Count);
}
