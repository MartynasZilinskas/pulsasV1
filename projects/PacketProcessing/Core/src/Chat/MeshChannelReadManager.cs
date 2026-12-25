using System.Collections.Immutable;
using System.Data;
using System.Linq.Expressions;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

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
        var query = db.Channels.AsNoTracking().Where(channel => channel.Public && channel.Active);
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
                .Where(channel => keys.Contains(channel.Id) && channel.Public && channel.Active)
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
                db.ChatMessages.Where(row => keys.Contains(row.Id)),
                keys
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
                        db.ChatMessages.Where(message => message.ChannelId == page.ChannelId),
                        includeReceptionCount: page.IncludeReceptionCount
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
        IQueryable<ChatMessage> messages,
        Guid[]? messageIds = null,
        bool includeReceptionCount = true
    )
    {
        var receptions = db.RetainedReceptions.Where(reception => reception.PacketId != null);
        if (messageIds is not null)
        {
            // EF ranks first arrivals in a separate window. Restrict its input too,
            // otherwise every live chat lookup sorts the entire reception history.
            receptions = receptions.Where(row =>
                row.Packet!.Content.ChatMessageId.HasValue
                && messageIds.Contains(row.Packet.Content.ChatMessageId.Value)
            );
        }
        return from message in messages.AsNoTracking()
            where message.Channel.Public && message.Channel.Active
            // The inner top-one join excludes orphans and supplies both the packet and first arrival.
            from first in receptions
                .Where(row => row.Packet!.Content.ChatMessageId == message.Id)
                .OrderBy(row => row.ArrivedAt)
                .ThenBy(row => row.PacketId)
                .ThenBy(row => row.Id)
                .Select(row => new
                {
                    PacketId = row.PacketId!.Value,
                    PacketPayloadId = row.Packet!.ContentId,
                    row.ArrivedAt,
                })
                .Take(1)
            from stats in receptions
                .Where(other => other.Packet!.Content.ChatMessageId == message.Id)
                .GroupBy(_ => 1)
                .Select(rows => new
                {
                    Last = rows.Max(row => row.ArrivedAt),
                    Count = includeReceptionCount ? rows.LongCount() : 0L,
                })
            select new MessageEvidence
            {
                Id = message.Id,
                ChannelId = message.ChannelId,
                Text = message.Text,
                ClaimedSenderName = message.ClaimedSenderName,
                SentAt = message.SentAt,
                FirstPacketId = first.PacketId,
                PacketPayloadId = first.PacketPayloadId,
                FirstArrivedAt = first.ArrivedAt,
                LastArrivedAt = stats.Last,
                ReceptionCount = stats.Count,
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
        public required Guid PacketPayloadId { get; init; }
        public required Instant FirstArrivedAt { get; init; }
        public required Instant LastArrivedAt { get; init; }
        public required long ReceptionCount { get; init; }

        public MessageRow ToMessageRow() =>
            new(
                Id,
                ChannelId,
                Text,
                ClaimedSenderName,
                SentAt,
                FirstPacketId,
                PacketPayloadId,
                FirstArrivedAt,
                LastArrivedAt,
                ReceptionCount
            );
    }

    public async Task<Dictionary<ReceptionPage, ReceptionPageResult>> ReadReceptionsAsync(
        IReadOnlyList<ReceptionPage> pages,
        CancellationToken cancellationToken
    )
    {
        if (pages.Count == 0)
        {
            return new();
        }

        var requests = pages.Distinct().ToArray();
        var countedIds = requests
            .Where(page => page.IncludeTotalCount)
            .Select(page => page.MessageId)
            .Distinct()
            .ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // Both statements must see the same packet links, receptions, and channel visibility.
        await using var transaction =
            countedIds.Length > 0
                ? await db.Database.BeginTransactionAsync(
                    IsolationLevel.RepeatableRead,
                    cancellationToken
                )
                : null;
        var linked = db
            .RetainedReceptions.AsNoTracking()
            .Where(reception =>
                reception.PacketId != null
                && reception.Packet!.Content.ChatMessage != null
                && reception.Packet.Content.ChatMessage.Channel.Public
                && reception.Packet.Content.ChatMessage.Channel.Active
            );
        var branches = requests
            .Select(
                (page, pageIndex) =>
                {
                    var query = linked.Where(reception =>
                        reception.Packet!.Content.ChatMessageId == page.MessageId
                    );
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
                        .Select(reception => new { PageIndex = pageIndex, reception.Id });
                }
            )
            .ToArray();
        // Project nodes after each branch has applied its own seek and limit, in the same SQL statement.
        var rows = await branches
            .Aggregate((left, right) => left.Concat(right))
            .Join(
                db.RetainedReceptions.AsNoTracking(),
                row => row.Id,
                reception => reception.Id,
                (row, reception) =>
                    new ReceptionPageMatch { PageIndex = row.PageIndex, Reception = reception }
            )
            .OrderBy(match => match.PageIndex)
            .ThenByDescending(match => match.Reception.ArrivedAt)
            .ThenByDescending(match => match.Reception.Id)
            .Select(ProjectReceptionPageNode())
            .ToArrayAsync(cancellationToken);

        var totals = transaction is null
            ? []
            : await linked
                .Where(reception =>
                    countedIds.Contains(reception.Packet!.Content.ChatMessageId!.Value)
                )
                .GroupBy(reception => reception.Packet!.Content.ChatMessageId!.Value)
                .Select(group => new { MessageId = group.Key, Count = group.LongCount() })
                .ToArrayAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        var rowsByPage = rows.ToLookup(row => row.PageIndex, row => row.Reception);
        var totalsByMessage = totals.ToDictionary(row => row.MessageId, row => row.Count);
        return requests
            .Select((page, index) => (page, index))
            .ToDictionary(
                item => item.page,
                item => new ReceptionPageResult(
                    [.. rowsByPage[item.index]],
                    item.page.IncludeTotalCount
                        ? Option.Some(totalsByMessage.GetValueOrDefault(item.page.MessageId))
                        : Option<long>.None
                )
            );
    }

    private static Expression<
        Func<ReceptionPageMatch, ReceptionPageNode>
    > ProjectReceptionPageNode()
    {
        // Keep the shared projection's client-side conversions in EF's final selector.
        Expression<Func<ReceptionPageMatch, MeshPacketReception>> source = match => match.Reception;
        var match = source.Parameters[0];
        var projection = ReceptionReadManager.Reception;
        var node = ReplacingExpressionVisitor.Replace(
            projection.Parameters[0],
            source.Body,
            projection.Body
        );
        Expression<Func<int, ReadReceptionResult, ReceptionPageNode>> result = (index, reception) =>
            new(index, reception);
        var body = ReplacingExpressionVisitor.Replace(
            result.Parameters,
            [Expression.Property(match, nameof(ReceptionPageMatch.PageIndex)), node],
            result.Body
        );
        return Expression.Lambda<Func<ReceptionPageMatch, ReceptionPageNode>>(body, match);
    }

    private record ReceptionPageMatch
    {
        public required int PageIndex { get; init; }
        public required MeshPacketReception Reception { get; init; }
    }

    private record ReceptionPageNode(int PageIndex, ReadReceptionResult Reception);
}
