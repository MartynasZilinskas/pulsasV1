using System.Collections.Immutable;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketPayloadReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public class MeshPacketPayloadReadManager(IDbContextFactory<TrackingDbContext> dbFactory)
    : IMeshPacketPayloadReadManager
{
    // Unknown legacy variants can still belong to a visible group. A variant with
    // only expired hearings, including a protected advert, is not ordinary history.
    private static IQueryable<MeshPacket> VisibleVariants(TrackingDbContext db) =>
        db.MeshPackets.Where(p =>
            db.RetainedReceptions.Any(r => r.PacketId == p.Id)
            || (!p.RetentionDeferred && !db.MeshPacketReceptions.Any(r => r.PacketId == p.Id))
        );

    public Task<ImmutableArray<PayloadRow>> ReadPayloadsAsync(
        int limit,
        Position? after,
        CancellationToken cancellationToken
    ) => ReadPayloadsCoreAsync(null, limit, after, cancellationToken);

    public Task<ImmutableArray<PayloadRow>> ReadPayloadsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    ) => ReadPayloadsCoreAsync(ids, ids.Count, null, cancellationToken);

    private async Task<ImmutableArray<PayloadRow>> ReadPayloadsCoreAsync(
        IReadOnlyList<Guid>? ids,
        int limit,
        Position? after,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var packets = db.MeshPackets.AsNoTracking();
        var receptions = db.RetainedReceptions.AsNoTracking();
        var variants = VisibleVariants(db);
        if (ids is not null)
        {
            var keys = ids.ToArray();
            packets = packets.Where(packet => keys.Contains(packet.ContentId));
        }

        // Find the first retained reception through the per-packet arrival index.
        var arrivals =
            from packet in packets
            from arrival in receptions
                .Where(row => row.PacketId == packet.Id)
                .OrderBy(row => row.ArrivedAt)
                .Take(1)
                .Select(row => new { packet.ContentId, row.ArrivedAt })
            select arrival;
        var payloads = arrivals
            .GroupBy(row => row.ContentId)
            .Select(rows => new { Id = rows.Key, First = rows.Min(row => row.ArrivedAt) });
        if (after is not null)
        {
            payloads = payloads.Where(payload =>
                EF.Functions.LessThan(
                    ValueTuple.Create(payload.First, payload.Id),
                    ValueTuple.Create(after.Time, after.Id)
                )
            );
        }

        // Limit before enriching and use one statement snapshot for all read data.
        var page = payloads
            .OrderByDescending(payload => payload.First)
            .ThenByDescending(payload => payload.Id)
            .Take(limit);
        var query =
            from payload in page
            join content in db.PacketContents on payload.Id equals content.Id
            // Every representative must have a reception at the payload minimum.
            from packet in db
                .MeshPackets.Where(packet => packet.ContentId == payload.Id)
                .Where(packet =>
                    receptions.Any(row =>
                        row.PacketId == packet.Id && row.ArrivedAt == payload.First
                    )
                )
                .OrderBy(packet => packet.Id)
                .Take(1)
            from stats in db
                .MeshPackets.Where(packet => packet.ContentId == payload.Id)
                .Join(receptions, packet => packet.Id, row => row.PacketId, (packet, row) => row)
                .GroupBy(_ => 1)
                .Select(rows => new
                {
                    Count = rows.LongCount(),
                    Last = rows.Max(row => row.ArrivedAt),
                    FirstPacketCount = rows.LongCount(row => row.PacketId == packet.Id),
                    FirstPacketLast = rows.Max(row =>
                        row.PacketId == packet.Id ? (Instant?)row.ArrivedAt : null
                    ),
                })
            orderby payload.First descending, payload.Id descending
            select new PayloadRow(
                content.Id,
                (short)content.Type,
                content.PayloadVersion,
                variants.LongCount(sibling => sibling.ContentId == payload.Id),
                stats.Count,
                payload.First,
                stats.Last,
                new PacketRow(
                    packet.Id,
                    packet.ShortHash,
                    packet.PacketHash,
                    packet.Type,
                    packet.RouteType,
                    packet.PathPrefixWidth,
                    packet.PathPrefixes,
                    content.PayloadVersion,
                    content.PayloadFacts,
                    ReceptionReadManager.ReadSignature(content.SignatureVerification.Status),
                    content.ChatMessage != null
                    && content.ChatMessage.Channel.Public
                    && content.ChatMessage.Channel.Active
                        ? content.ChatMessageId
                        : null,
                    packet.ContentId,
                    new(stats.FirstPacketCount, payload.First, stats.FirstPacketLast),
                    packet.TransportCodes,
                    packet.Scope != null ? packet.Scope.Name : null,
                    packet.DisplayAlias
                ),
                content.DisplayAlias
            );
        return [.. await query.ToArrayAsync(cancellationToken)];
    }

    public async Task<ImmutableArray<PacketPageRow>> ReadPacketsAsync(
        IReadOnlyList<PacketPage> pages,
        CancellationToken cancellationToken
    )
    {
        if (pages.Count == 0)
        {
            return [];
        }
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        // Slice each request before joining its keys back for details and statistics.
        var keys = pages
            .Select(
                (page, pageIndex) =>
                {
                    var packets = VisibleVariants(db)
                        .Where(packet =>
                            packet.ContentId == page.PayloadId
                            && db.RetainedReceptions.Any(r => r.Packet!.ContentId == page.PayloadId)
                        );
                    if (page.After is { } after)
                    {
                        packets = packets.Where(packet => packet.Id.CompareTo(after) > 0);
                    }
                    return packets
                        .OrderBy(packet => packet.Id)
                        .Take(page.Limit)
                        .Select(packet => new { PageIndex = pageIndex, packet.Id });
                }
            )
            .Aggregate((batch, page) => batch.Concat(page));
        var query =
            from key in keys
            join packet in db.MeshPackets on key.Id equals packet.Id
            from stats in db
                .RetainedReceptions.Where(row => row.PacketId == packet.Id)
                .GroupBy(_ => 1)
                .Select(rows => new
                {
                    Count = (long?)rows.LongCount(),
                    First = (Instant?)rows.Min(row => row.ArrivedAt),
                    Last = (Instant?)rows.Max(row => row.ArrivedAt),
                })
                .DefaultIfEmpty()
            orderby key.PageIndex, packet.Id
            select new PacketPageRow(
                key.PageIndex,
                new PacketRow(
                    packet.Id,
                    packet.ShortHash,
                    packet.PacketHash,
                    packet.Type,
                    packet.RouteType,
                    packet.PathPrefixWidth,
                    packet.PathPrefixes,
                    packet.Content.PayloadVersion,
                    packet.Content.PayloadFacts,
                    ReceptionReadManager.ReadSignature(packet.Content.SignatureVerification.Status),
                    packet.Content.ChatMessage != null
                    && packet.Content.ChatMessage.Channel.Public
                    && packet.Content.ChatMessage.Channel.Active
                        ? packet.Content.ChatMessageId
                        : null,
                    packet.ContentId,
                    new(stats!.Count ?? 0, stats.First, stats.Last),
                    packet.TransportCodes,
                    packet.Scope != null ? packet.Scope.Name : null,
                    packet.DisplayAlias
                )
            );
        return [.. await query.ToArrayAsync(cancellationToken)];
    }

    public async Task<ImmutableArray<PacketRow>> ReadPacketsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        return
        [
            .. await VisibleVariants(db)
                .AsNoTracking()
                .Where(packet => keys.Contains(packet.Id))
                .Where(packet =>
                    db.MeshPackets.Any(sibling =>
                        sibling.ContentId == packet.ContentId
                        && db.RetainedReceptions.Any(reception => reception.PacketId == sibling.Id)
                    )
                )
                .Select(packet => new PacketRow(
                    packet.Id,
                    packet.ShortHash,
                    packet.PacketHash,
                    packet.Type,
                    packet.RouteType,
                    packet.PathPrefixWidth,
                    packet.PathPrefixes,
                    packet.Content.PayloadVersion,
                    packet.Content.PayloadFacts,
                    ReceptionReadManager.ReadSignature(packet.Content.SignatureVerification.Status),
                    packet.Content.ChatMessage != null
                    && packet.Content.ChatMessage.Channel.Public
                    && packet.Content.ChatMessage.Channel.Active
                        ? packet.Content.ChatMessageId
                        : null,
                    packet.ContentId,
                    null,
                    packet.TransportCodes,
                    packet.Scope != null ? packet.Scope.Name : null,
                    packet.DisplayAlias
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<ReceptionPageRow>> ReadHistoryAsync(
        IReadOnlyList<ReceptionPage> pages,
        CancellationToken cancellationToken
    )
    {
        if (pages.Count == 0)
        {
            return [];
        }
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = pages
            .Select(
                (page, pageIndex) =>
                {
                    var receptions = page.ForPacket
                        ? db.RetainedReceptions.Where(row => row.PacketId == page.ParentId)
                        : db.RetainedReceptions.Where(row =>
                            row.Packet!.ContentId == page.ParentId
                        );
                    if (page.After is { } after)
                    {
                        receptions = receptions.Where(row =>
                            EF.Functions.LessThan(
                                ValueTuple.Create(row.ArrivedAt, row.Id),
                                ValueTuple.Create(after.Time, after.Id)
                            )
                        );
                    }
                    return receptions
                        .OrderByDescending(row => row.ArrivedAt)
                        .ThenByDescending(row => row.Id)
                        .Take(page.Limit)
                        .Select(row => new { PageIndex = pageIndex, row.Id });
                }
            )
            .Aggregate((batch, page) => batch.Concat(page));
        return
        [
            .. await keys.Join(
                    db.RetainedReceptions,
                    key => key.Id,
                    reception => reception.Id,
                    (key, reception) =>
                        new ReceptionPageMatch { PageIndex = key.PageIndex, Reception = reception }
                )
                .OrderBy(match => match.PageIndex)
                .ThenByDescending(match => match.Reception.ArrivedAt)
                .ThenByDescending(match => match.Reception.Id)
                .Select(ProjectReceptionPage())
                .ToArrayAsync(cancellationToken),
        ];
    }

    private static Expression<Func<ReceptionPageMatch, ReceptionPageRow>> ProjectReceptionPage()
    {
        // Keep the shared projection's client-side conversions in the final selector.
        Expression<Func<ReceptionPageMatch, MeshPacketReception>> source = match => match.Reception;
        var match = source.Parameters[0];
        var projection = ReceptionReadManager.Reception;
        var reception = ReplacingExpressionVisitor.Replace(
            projection.Parameters[0],
            source.Body,
            projection.Body
        );
        Expression<Func<int, IReceptionReadManager.ReadReceptionResult, ReceptionPageRow>> result =
            (index, row) => new(index, row);
        var body = ReplacingExpressionVisitor.Replace(
            result.Parameters,
            [Expression.Property(match, nameof(ReceptionPageMatch.PageIndex)), reception],
            result.Body
        );
        return Expression.Lambda<Func<ReceptionPageMatch, ReceptionPageRow>>(body, match);
    }

    private record ReceptionPageMatch
    {
        public required int PageIndex { get; init; }
        public required MeshPacketReception Reception { get; init; }
    }

    public async Task<ImmutableArray<PacketStatsRow>> ReadPacketStatsAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        return
        [
            .. await db
                .RetainedReceptions.Where(row =>
                    row.PacketId.HasValue && keys.Contains(row.PacketId.Value)
                )
                .GroupBy(row => row.PacketId!.Value)
                .Select(rows => new PacketStatsRow(
                    rows.Key,
                    rows.LongCount(),
                    rows.Min(row => row.ArrivedAt),
                    rows.Max(row => row.ArrivedAt)
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }
}
