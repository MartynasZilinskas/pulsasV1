using System.Collections.Immutable;
using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class MeshPacketGroupReadManager(
    IDbContextFactory<TrackingDbContext> dbFactory,
    HopPrefixPolicy policy
) : IMeshPacketGroupReadManager
{
    private IQueryable<MeshPacketReception> Matching(TrackingDbContext db, ReceptionFilter filter)
    {
        var rows = ReceptionReadManager.ApplyFilter(
            db,
            policy,
            db.MeshPacketReceptions.AsNoTracking(),
            filter
        );
        // Exact search precedence is global to the filtered feed, even for one selected group.
        return filter.Search is { } term ? ReceptionReadManager.ApplySearch(db, rows, term) : rows;
    }

    public async Task<ImmutableHashSet<Guid>> ReadMatchingIdsAsync(
        ReceptionFilter filter,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var matches = Matching(db, filter);
        return
        [
            .. await db
                .PacketContents.Where(content =>
                    ids.Contains(content.Id) && matches.Any(r => r.Packet!.ContentId == content.Id)
                )
                .Select(content => content.Id)
                .ToArrayAsync(cancellationToken),
        ];
    }

    private record Arrival
    {
        public Guid Id { get; init; }
        public int Kind { get; init; }
        public Instant Time { get; init; }
        public PacketType? Type { get; init; }
    }

    private static IQueryable<Arrival> Arrivals(IQueryable<MeshPacketReception> rows) =>
        rows.GroupBy(row => new
            {
                Id = (Guid?)row.Packet!.ContentId ?? row.Id,
                Kind = row.PacketId == null ? 1 : 0,
                Type = (PacketType?)row.Packet!.Type,
            })
            .Select(g => new Arrival
            {
                Id = g.Key.Id,
                Kind = g.Key.Kind,
                Type = g.Key.Type,
                Time = g.Min(r => r.ArrivedAt),
            });

    public async Task<ImmutableArray<HistogramCount>> ReadHistogramAsync(
        ReceptionFilter filter,
        Instant from,
        Instant to,
        long intervalSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = ReceptionReadManager.ApplyFilter(
            db,
            policy,
            db.MeshPacketReceptions,
            filter with
            {
                ArrivedFrom = from,
                ArrivedTo = to,
            }
        );
        var width = Duration.FromSeconds(intervalSeconds);
        return
        [
            .. await Arrivals(rows)
                .GroupBy(row => new
                {
                    Bucket = ArrivalBuckets.Bin(width, row.Time, NodaConstants.UnixEpoch),
                    row.Type,
                })
                .Select(g => new HistogramCount(g.Key.Bucket, (short?)g.Key.Type, g.LongCount()))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<History> ReadHistoryAsync(
        HistoryRequest request,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var matching = Matching(db, request.Filter);
        var arrivals = Arrivals(matching);
        if (request.GroupIds is { } ids)
        {
            arrivals = arrivals.Where(a => a.Kind == 0 && ids.Contains(a.Id));
        }

        var boundary = request.Boundary;
        if (request.AroundReceptionId is { } anchor)
        {
            var key = await matching
                .Where(r => r.Id == anchor)
                .Select(r => new
                {
                    Id = (Guid?)r.Packet!.ContentId ?? r.Id,
                    Kind = r.PacketId == null ? 1 : 0,
                })
                .SingleOrDefaultAsync(cancellationToken);
            if (key != null)
            {
                boundary = await arrivals
                    .Where(a => a.Id == key.Id && a.Kind == key.Kind)
                    .Select(a => new GroupPosition(a.Time, a.Kind, a.Id))
                    .SingleAsync(cancellationToken);
            }
        }
        var page = arrivals;
        if (boundary != null)
        {
            page =
                request.Backward
                    ? page.Where(a =>
                        EF.Functions.GreaterThan(
                            ValueTuple.Create(a.Time, a.Kind, a.Id),
                            ValueTuple.Create(boundary.Time, boundary.Kind, boundary.Id)
                        )
                    )
                : request.AroundReceptionId != null
                    ? page.Where(a =>
                        EF.Functions.LessThanOrEqual(
                            ValueTuple.Create(a.Time, a.Kind, a.Id),
                            ValueTuple.Create(boundary.Time, boundary.Kind, boundary.Id)
                        )
                    )
                : page.Where(a =>
                    EF.Functions.LessThan(
                        ValueTuple.Create(a.Time, a.Kind, a.Id),
                        ValueTuple.Create(boundary.Time, boundary.Kind, boundary.Id)
                    )
                );
        }
        var ordered = request.Backward
            ? page.OrderBy(a => a.Time).ThenBy(a => a.Kind).ThenBy(a => a.Id)
            : page.OrderByDescending(a => a.Time)
                .ThenByDescending(a => a.Kind)
                .ThenByDescending(a => a.Id);
        var keys = await ordered.Take(request.Limit).ToArrayAsync(cancellationToken);
        if (keys.Length == 0)
        {
            return new([], false);
        }

        var edge = keys[0];
        var opposite =
            boundary != null
            && (
                request.Backward
                    ? await arrivals.AnyAsync(
                        a =>
                            EF.Functions.LessThan(
                                ValueTuple.Create(a.Time, a.Kind, a.Id),
                                ValueTuple.Create(edge.Time, edge.Kind, edge.Id)
                            ),
                        cancellationToken
                    )
                    : await arrivals.AnyAsync(
                        a =>
                            EF.Functions.GreaterThan(
                                ValueTuple.Create(a.Time, a.Kind, a.Id),
                                ValueTuple.Create(edge.Time, edge.Kind, edge.Id)
                            ),
                        cancellationToken
                    )
            );

        var groups = keys.Where(a => a.Kind == 0).Select(a => a.Id).ToArray();
        var selected = await SummariesAsync(matching, groups, cancellationToken);
        var f = request.Filter;
        var full =
            f.Search == null
            && f.Forwarding == null
            && f.ArrivedFrom == null
            && f.ArrivedTo == null
            && f.ObserverIds.IsEmpty
            && f.RegionCodes.IsEmpty
            && f.PacketTypes.IsEmpty
                ? selected
                : await SummariesAsync(db.MeshPacketReceptions, groups, cancellationToken);
        var aliases = await db
            .PacketContents.Where(c => groups.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => c.DisplayAlias, cancellationToken);
        var firstIds = keys.Select(a => a.Kind == 0 ? selected[a.Id].FirstReceptionId : a.Id)
            .ToArray();
        var first = await db
            .MeshPacketReceptions.Where(r => firstIds.Contains(r.Id))
            .Select(ReceptionReadManager.Reception)
            .ToDictionaryAsync(r => r.Id, cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        return new(
            [
                .. keys.Select(
                    (a, i) =>
                        new HistoryRow(
                            new(a.Time, a.Kind, a.Id),
                            first[firstIds[i]],
                            a.Kind == 0 ? aliases[a.Id] : null,
                            a.Kind == 0 ? selected[a.Id] : null,
                            a.Kind == 0 ? full[a.Id] : null
                        )
                ),
            ],
            opposite
        );
    }

    private static async Task<Dictionary<Guid, Summary>> SummariesAsync(
        IQueryable<MeshPacketReception> source,
        Guid[] groups,
        CancellationToken cancellationToken
    )
    {
        if (groups.Length == 0)
        {
            return [];
        }

        var rows = source.Where(r => groups.Contains(r.Packet!.ContentId));
        var totals = await rows.GroupBy(r => r.Packet!.ContentId)
            .Select(g => new
            {
                Id = g.Key,
                First = g.Min(r => r.ArrivedAt),
                Last = g.Max(r => r.ArrivedAt),
                Count = g.LongCount(),
                ObserverCount = g.Select(r => r.ObserverId).Distinct().LongCount(),
                RegionCount = g.Select(r => r.RegionCode).Distinct().LongCount(),
            })
            .ToArrayAsync(cancellationToken);
        var routes = (
            await rows.Select(r => new { Id = r.Packet!.ContentId, r.Packet.RouteType })
                .Distinct()
                .ToArrayAsync(cancellationToken)
        ).ToLookup(r => r.Id, r => r.RouteType);
        var paths = await WithPath(rows)
            .GroupBy(r => new { r.GroupId, r.Key })
            .Select(g => new
            {
                g.Key.GroupId,
                g.Key.Key,
                Count = g.LongCount(),
                Observers = g.Select(r => r.ObserverId).Distinct().LongCount(),
            })
            .GroupBy(p => p.GroupId)
            .Select(g => new
            {
                Id = g.Key,
                Count = g.LongCount(p => p.Key != Unknown),
                UnknownCount = g.Sum(p => p.Key == Unknown ? p.Count : 0),
                Repeats = g.Sum(p => p.Key == Unknown ? 0 : p.Count - p.Observers),
            })
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        var regions = rows.GroupBy(r => new { r.Packet!.ContentId, r.RegionCode })
            .Select(g => new
            {
                Id = g.Key.ContentId,
                Code = g.Key.RegionCode,
                Time = g.Min(r => r.ArrivedAt),
            });
        var previews = await regions
            .GroupBy(r => r.Id)
            .Select(g => new
            {
                Id = g.Key,
                First = g.OrderBy(r => r.Time).ThenBy(r => r.Code).Select(r => r.Code).First(),
                Second = g.OrderBy(r => r.Time)
                    .ThenBy(r => r.Code)
                    .Select(r => r.Code)
                    .Skip(1)
                    .FirstOrDefault(),
            })
            .ToDictionaryAsync(p => p.Id, cancellationToken);
        // Project a row rather than a scalar First(): EF uses a partitioned row number
        // instead of repeating an ordered scan of the reception feed per group.
        var first = await rows.GroupBy(r => r.Packet!.ContentId)
            .Select(g =>
                g.OrderBy(r => r.ArrivedAt)
                    .ThenBy(r => r.Id)
                    .Select(r => new
                    {
                        r.Packet!.ContentId,
                        r.Id,
                        Observer = new ObserverRow(
                            r.ObserverId,
                            r.Observer.PublicKey,
                            r.Observer.Name,
                            r.Observer.ModifiedAt,
                            r.Observer.LastOnlineAt,
                            r.Observer.LastStatusAt,
                            r.Observer.OnlineSince,
                            r.Observer.StatusRegionCode,
                            r.Observer.FirmwareVersion,
                            r.Observer.HardwareModel,
                            r.Observer.ClientVersion,
                            r.Observer.DeviceUptimeSeconds
                        ),
                    })
                    .First()
            )
            .ToDictionaryAsync(r => r.ContentId, cancellationToken);
        return totals.ToDictionary(
            t => t.Id,
            t =>
            {
                var path = paths[t.Id];
                var preview = previews[t.Id];
                var earliest = first[t.Id];
                return new Summary(
                    t.First,
                    t.Last,
                    earliest.Id,
                    t.Count,
                    path.Count,
                    path.UnknownCount,
                    path.Repeats,
                    t.ObserverCount,
                    t.ObserverCount == 1 ? earliest.Observer : null,
                    t.RegionCount,
                    preview.Second == null ? [preview.First] : [preview.First, preview.Second],
                    [.. routes[t.Id].Order()]
                );
            }
        );
    }
}
