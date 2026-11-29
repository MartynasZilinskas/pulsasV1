using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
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
        var messages = await ProjectPublicMessages(
                db,
                db.ChatMessages.Where(row => keys.Contains(row.Id))
            )
            .ToArrayAsync(cancellationToken);
        return [.. messages.Select(row => row.ToMessageRow())];
    }

    public async Task<ImmutableArray<MessageRow>> ReadLatestMessagesAsync(
        IReadOnlyList<Guid> channelIds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var ids = channelIds.ToArray();
        var messages = ProjectPublicMessages(
            db,
            db.ChatMessages.Where(row => ids.Contains(row.ChannelId))
        );
        var latest = await db
            .Channels.AsNoTracking()
            .Where(channel => ids.Contains(channel.Id))
            .SelectMany(channel =>
                messages
                    .Where(row => row.ChannelId == channel.Id)
                    .OrderByDescending(row => row.FirstArrivedAt)
                    .ThenByDescending(row => row.Id)
                    .Take(1)
            )
            .ToArrayAsync(cancellationToken);
        return [.. latest.Select(row => row.ToMessageRow())];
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
                    var query = ProjectPublicMessages(
                        db,
                        db.ChatMessages.Where(message => message.ChannelId == page.ChannelId)
                    );
                    if (page.AfterTime is { } time && page.AfterId is { } id)
                    {
                        query = query.Where(row =>
                            row.FirstArrivedAt < time
                            || (row.FirstArrivedAt == time && row.Id.CompareTo(id) < 0)
                        );
                    }
                    return query
                        .OrderByDescending(row => row.FirstArrivedAt)
                        .ThenByDescending(row => row.Id)
                        .Take(page.Limit)
                        .Select(row => new { PageIndex = pageIndex, Message = row });
                }
            )
            .ToArray();
        var rows = await branches
            .Aggregate((left, right) => left.Concat(right))
            .OrderBy(row => row.PageIndex)
            .ThenByDescending(row => row.Message.FirstArrivedAt)
            .ThenByDescending(row => row.Message.Id)
            .ToArrayAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new MessagePageRow(row.PageIndex, row.Message.ToMessageRow())),
        ];
    }

    private static IQueryable<MessageEvidence> ProjectPublicMessages(
        TrackingDbContext db,
        IQueryable<ChatMessage> messages
    )
    {
        var receptions =
            from packet in db.MeshPackets
            join reception in db.MeshPacketReceptions on packet.Id equals reception.PacketId
            select new
            {
                packet.ChatMessageId,
                PacketId = packet.Id,
                reception.Id,
                reception.ArrivedAt,
            };
        return from message in messages.AsNoTracking()
            where message.Channel.Public
            // The inner top-one join excludes orphans and supplies both the packet and first arrival.
            from first in receptions
                .Where(row => row.ChatMessageId == message.Id)
                .OrderBy(row => row.ArrivedAt)
                .ThenBy(row => row.PacketId)
                .ThenBy(row => row.Id)
                .Select(row => new
                {
                    row.PacketId,
                    row.ArrivedAt,
                    LastArrivedAt = receptions
                        .Where(other => other.ChatMessageId == message.Id)
                        .Max(other => other.ArrivedAt),
                })
                .Take(1)
            select new MessageEvidence
            {
                Id = message.Id,
                ChannelId = message.ChannelId,
                Text = message.Text,
                ClaimedSenderName = message.ClaimedSenderName,
                SentAt = message.SentAt,
                FirstPacketId = first.PacketId,
                FirstArrivedAt = first.ArrivedAt,
                LastArrivedAt = first.LastArrivedAt,
            };
    }

    private record MessageEvidence
    {
        public required Guid Id { get; init; }
        public required Guid ChannelId { get; init; }
        public required string Text { get; init; }
        public string? ClaimedSenderName { get; init; }
        public required Instant SentAt { get; init; }
        public required Guid FirstPacketId { get; init; }
        public required Instant FirstArrivedAt { get; init; }
        public required Instant LastArrivedAt { get; init; }

        public MessageRow ToMessageRow() =>
            new(
                Id,
                ChannelId,
                Text,
                ClaimedSenderName,
                SentAt,
                FirstPacketId,
                FirstArrivedAt,
                LastArrivedAt
            );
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
