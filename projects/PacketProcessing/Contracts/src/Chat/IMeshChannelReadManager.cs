using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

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
    Task<Dictionary<ReceptionPage, ReceptionPageResult>> ReadReceptionsAsync(
        IReadOnlyList<ReceptionPage> pages,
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
        Guid PacketPayloadId,
        Instant FirstArrivedAt,
        Instant LastArrivedAt,
        long ReceptionCount = 0
    );

    public record MessagePage(
        Guid ChannelId,
        int Limit,
        Instant? AfterTime,
        Guid? AfterId,
        bool IncludeReceptionCount = true
    );

    public record MessagePageRow(int PageIndex, MessageRow Message);

    public record ReceptionPage(
        Guid MessageId,
        int Limit,
        Instant? AfterTime,
        Guid? AfterId,
        bool IncludeTotalCount
    );

    public record ReceptionPageResult(
        ImmutableArray<ReadReceptionResult> Receptions,
        Option<long> TotalCount
    );
}
