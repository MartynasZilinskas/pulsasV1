using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.Persistence;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;

namespace Pulsas.PacketProcessing.Core.Chat;

public class MeshChannelReadManager(IDbContextFactory<TrackingDbContext> dbFactory)
    : IMeshChannelReadManager
{
    public async Task<ImmutableArray<ChannelRow>> ReadChannelsAsync(
        int limit,
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Channels.AsNoTracking().Where(channel => channel.Public);
        if (after is { } id)
        {
            query = query.Where(channel => channel.Id.CompareTo(id) > 0);
        }
        return
        [
            .. await query
                .OrderBy(channel => channel.Id)
                .Take(limit)
                .Select(channel => new ChannelRow(channel.Id, channel.Name, channel.Kind))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<ChannelRow>> ReadPublicChannelsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        return
        [
            .. await db
                .Channels.AsNoTracking()
                .Where(channel => keys.Contains(channel.Id) && channel.Public)
                .Select(channel => new ChannelRow(channel.Id, channel.Name, channel.Kind))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<MessageRow>> ReadPublicMessagesByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        var messages = await db
            .ChatMessages.AsNoTracking()
            .Where(row => keys.Contains(row.Id) && row.Channel.Public)
            .Select(row => new
            {
                row.Id,
                row.ChannelId,
                row.Text,
                row.ClaimedSenderName,
                row.SentAt,
                First = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == row.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .OrderBy(reception => reception.ArrivedAt)
                    .ThenBy(reception => reception.PacketId)
                    .ThenBy(reception => reception.Id)
                    .Select(reception => new
                    {
                        PacketId = reception.PacketId!.Value,
                        reception.ArrivedAt,
                    })
                    .FirstOrDefault(),
                FirstAt = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == row.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .Min(reception => (Instant?)reception.ArrivedAt),
                LastAt = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == row.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .Max(reception => (Instant?)reception.ArrivedAt),
            })
            .ToArrayAsync(cancellationToken);
        return
        [
            .. messages
                .Where(message =>
                    message.First is not null
                    && message.FirstAt is not null
                    && message.LastAt is not null
                )
                .Select(message => new MessageRow(
                    message.Id,
                    message.ChannelId,
                    message.Text,
                    message.ClaimedSenderName,
                    message.SentAt,
                    message.First!.PacketId,
                    message.FirstAt!.Value,
                    message.LastAt!.Value
                )),
        ];
    }

    public async Task<ImmutableArray<MessageRow>> ReadLatestMessagesAsync(
        IReadOnlyList<Guid> channelIds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = channelIds.ToArray();
        var channels = await db
            .ChatMessages.AsNoTracking()
            .Where(message => ids.Contains(message.ChannelId) && message.Channel.Public)
            .Select(message => new
            {
                message.ChannelId,
                message.Id,
                message.Text,
                message.ClaimedSenderName,
                message.SentAt,
                First = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .OrderBy(reception => reception.ArrivedAt)
                    .ThenBy(reception => reception.PacketId)
                    .ThenBy(reception => reception.Id)
                    .Select(reception => new
                    {
                        PacketId = reception.PacketId!.Value,
                        reception.ArrivedAt,
                    })
                    .FirstOrDefault(),
                FirstAt = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .Min(reception => (Instant?)reception.ArrivedAt),
                LastAt = db
                    .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                    .SelectMany(packet =>
                        db.MeshPacketReceptions.Where(reception => reception.PacketId == packet.Id)
                    )
                    .Max(reception => (Instant?)reception.ArrivedAt),
            })
            .Where(row => row.First != null && row.FirstAt != null && row.LastAt != null)
            .GroupBy(row => row.ChannelId)
            .Select(group =>
                group.OrderByDescending(row => row.FirstAt).ThenByDescending(row => row.Id).First()
            )
            .ToArrayAsync(cancellationToken);
        return
        [
            .. channels.Select(row => new MessageRow(
                row.Id,
                row.ChannelId,
                row.Text,
                row.ClaimedSenderName,
                row.SentAt,
                row.First!.PacketId,
                row.FirstAt!.Value,
                row.LastAt!.Value
            )),
        ];
    }

    public async Task<ImmutableArray<MessagePageRow>> ReadMessagesAsync(
        IReadOnlyList<MessagePage> pages,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (pages.Count == 0)
        {
            return [];
        }

        var branches = pages
            .Select(
                (page, pageIndex) =>
                {
                    var query = db
                        .ChatMessages.AsNoTracking()
                        .Where(message =>
                            message.ChannelId == page.ChannelId && message.Channel.Public
                        )
                        .Select(message => new
                        {
                            Message = message,
                            First = db
                                .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                                .SelectMany(packet =>
                                    db.MeshPacketReceptions.Where(reception =>
                                        reception.PacketId == packet.Id
                                    )
                                )
                                .OrderBy(reception => reception.ArrivedAt)
                                .ThenBy(reception => reception.PacketId)
                                .ThenBy(reception => reception.Id)
                                .Select(reception => new
                                {
                                    PacketId = reception.PacketId!.Value,
                                    reception.ArrivedAt,
                                })
                                .FirstOrDefault(),
                            FirstAt = db
                                .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                                .SelectMany(packet =>
                                    db.MeshPacketReceptions.Where(reception =>
                                        reception.PacketId == packet.Id
                                    )
                                )
                                .Min(reception => (Instant?)reception.ArrivedAt),
                            LastAt = db
                                .MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                                .SelectMany(packet =>
                                    db.MeshPacketReceptions.Where(reception =>
                                        reception.PacketId == packet.Id
                                    )
                                )
                                .Max(reception => (Instant?)reception.ArrivedAt),
                        })
                        .Where(row =>
                            row.First != null && row.FirstAt != null && row.LastAt != null
                        );
                    if (page.AfterTime is { } time && page.AfterId is { } id)
                    {
                        query = query.Where(row =>
                            row.FirstAt < time
                            || (row.FirstAt == time && row.Message.Id.CompareTo(id) < 0)
                        );
                    }
                    return query
                        .OrderByDescending(row => row.FirstAt)
                        .ThenByDescending(row => row.Message.Id)
                        .Take(page.Limit)
                        .Select(row => new
                        {
                            PageIndex = pageIndex,
                            row.Message.Id,
                            row.Message.ChannelId,
                            row.Message.Text,
                            row.Message.ClaimedSenderName,
                            row.Message.SentAt,
                            FirstPacketId = row.First!.PacketId,
                            FirstArrivedAt = row.FirstAt!.Value,
                            LastArrivedAt = row.LastAt!.Value,
                        });
                }
            )
            .ToArray();
        var rows = await branches
            .Aggregate((left, right) => left.Concat(right))
            .OrderBy(row => row.PageIndex)
            .ThenByDescending(row => row.FirstArrivedAt)
            .ThenByDescending(row => row.Id)
            .ToArrayAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new MessagePageRow(
                row.PageIndex,
                new MessageRow(
                    row.Id,
                    row.ChannelId,
                    row.Text,
                    row.ClaimedSenderName,
                    row.SentAt,
                    row.FirstPacketId,
                    row.FirstArrivedAt,
                    row.LastArrivedAt
                )
            )),
        ];
    }

    public async Task<ImmutableArray<ReceptionPageSliceRow>> ReadReceptionsAsync(
        IReadOnlyList<ReceptionPage> pages,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (pages.Count == 0)
        {
            return [];
        }
        var branches = pages
            .Select(
                (page, pageIndex) =>
                {
                    var linked = db
                        .MeshPacketReceptions.AsNoTracking()
                        .Where(reception =>
                            reception.PacketId != null
                            && db.ChatMessages.Any(message =>
                                message.Id == page.MessageId && message.Channel.Public
                            )
                            && db.MeshPackets.Any(packet =>
                                packet.Id == reception.PacketId
                                && packet.ChatMessageId == page.MessageId
                            )
                        );
                    var query = linked;
                    if (page.AfterTime is { } time && page.AfterId is { } id)
                    {
                        query = query.Where(reception =>
                            reception.ArrivedAt < time
                            || (reception.ArrivedAt == time && reception.Id.CompareTo(id) < 0)
                        );
                    }
                    return query
                        .OrderByDescending(reception => reception.ArrivedAt)
                        .ThenByDescending(reception => reception.Id)
                        .Take(page.Limit)
                        .Select(reception => new
                        {
                            PageIndex = pageIndex,
                            reception.Id,
                            reception.ArrivedAt,
                        });
                }
            )
            .ToArray();
        var rows = await branches
            .Aggregate((left, right) => left.Concat(right))
            .OrderBy(row => row.PageIndex)
            .ThenByDescending(row => row.ArrivedAt)
            .ThenByDescending(row => row.Id)
            .ToArrayAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new ReceptionPageSliceRow(row.PageIndex, row.Id, row.ArrivedAt)),
        ];
    }

    public async Task<ImmutableArray<ReceptionCountRow>> ReadReceptionCountsAsync(
        IReadOnlyList<Guid> messageIds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = messageIds.Distinct().ToArray();
        return
        [
            .. await db
                .ChatMessages.AsNoTracking()
                .Where(message => ids.Contains(message.Id) && message.Channel.Public)
                .Select(message => new ReceptionCountRow(
                    message.Id,
                    db.MeshPackets.Where(packet => packet.ChatMessageId == message.Id)
                        .Join(
                            db.MeshPacketReceptions,
                            packet => packet.Id,
                            reception => reception.PacketId,
                            (_, _) => 1L
                        )
                        .LongCount()
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }
}
