using System.Collections.Immutable;
using System.Data;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class MeshPacketGroupReadManager
{
    private const string Unknown = "unknown";

    private class Hearing
    {
        public Guid GroupId { get; init; }
        public Guid Id { get; init; }
        public Instant Time { get; init; }
        public Guid ObserverId { get; init; }
        public required string Key { get; init; }
    }

    // A sortable, lossless key: fixed-width length, ordered prefixes, kind and width.
    // '!' sorts before every hex digit, including when one prefix is shorter.
    // TRACE carries a progress length, never a sequence of repeater identities.
    private static IQueryable<Hearing> WithPath(IQueryable<MeshPacketReception> rows) =>
        from r in rows
        let p = r.Packet!
        let width = p.PathPrefixWidth
        let trace = p.Type == PacketType.Trace
        let length = trace ? (int?)p.TraceProgressLength : p.PathPrefixes!.Length
        let sequence = trace ? "" : string.Join("!", p.PathPrefixes!)
        let supported = p.Content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
            && width >= 1
            && width <= 3
            && length >= 0
            && length <= 63
            && length * width <= PacketCodec.MaximumPathLength
            && (
                trace
                || (
                    p.PathPrefixes != null
                    && (
                        length == 0
                        || (
                            sequence.Length == length * (2 * width + 1) - 1
                            && Regex.IsMatch(
                                sequence,
                                "^([0-9a-f]{"
                                    + (2 * width).ToString()
                                    + "}!)*[0-9a-f]{"
                                    + (2 * width).ToString()
                                    + "}$"
                            )
                        )
                    )
                )
            )
        let kind = trace ? "T"
        : p.RouteType == RouteType.Flood || p.RouteType == RouteType.TransportFlood ? "F"
        : "D"
        select new Hearing
        {
            GroupId = p.ContentId,
            Id = r.Id,
            Time = r.ArrivedAt,
            ObserverId = r.ObserverId,
            Key = EF.Functions.Collate(
                supported
                    ? (100 + length!.Value).ToString()
                        + ":"
                        + sequence
                        + "!"
                        + kind
                        + width.ToString()
                    : Unknown,
                "C"
            ),
        };

    private static PathEvidence? Decode(string key)
    {
        if (key == Unknown)
        {
            return null;
        }

        var kind = key[^2] switch
        {
            'T' => PathAssessmentKind.TraceProgress,
            'F' => PathAssessmentKind.FloodHistory,
            'D' => PathAssessmentKind.DirectRemainingRoute,
            _ => throw new InvalidOperationException("Unknown path semantics."),
        };
        var length =
            int.Parse(key.AsSpan(0, 3), System.Globalization.CultureInfo.InvariantCulture) - 100;
        var trace = kind == PathAssessmentKind.TraceProgress;
        return new(
            kind,
            (short)(key[^1] - '0'),
            trace ? null
                : length == 0 ? []
                : key[4..^3].Split('!'),
            trace ? length : null
        );
    }

    private static IQueryable<MeshPacketReception> Evidence(
        TrackingDbContext db,
        EvidencePage page
    ) =>
        (page.Full ? db.MeshPacketReceptions.AsNoTracking() : Matching(db, page.Filter)).Where(r =>
            r.Packet!.ContentId == page.GroupId
        );

    public async Task<ImmutableArray<PathRow>> ReadPathsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = WithPath(Evidence(db, page));
        if (page.PathKey is { } path)
        {
            rows = rows.Where(r => r.Key == path);
        }
        if (page.AfterKey is { } key)
        {
            rows = rows.Where(r => string.Compare(r.Key, key) > 0);
        }

        return
        [
            .. await rows.GroupBy(r => r.Key)
                .OrderBy(g => g.Key)
                .Take(page.Limit)
                .Select(g => new PathRow(
                    g.Key,
                    Decode(g.Key),
                    g.LongCount(),
                    g.Key == Unknown
                        ? 0
                        : g.LongCount() - g.Select(r => r.ObserverId).Distinct().LongCount()
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<RegionCount>> ReadRegionsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var regions = Evidence(db, page)
            .GroupBy(r => r.RegionCode)
            .Select(g => new
            {
                Code = g.Key,
                Count = g.LongCount(),
                First = g.Min(r => r.ArrivedAt),
                FirstId = g.OrderBy(r => r.ArrivedAt).ThenBy(r => r.Id).Select(r => r.Id).First(),
            });
        if (page.After is { } after)
        {
            regions = regions.Where(r =>
                r.First > after.Time
                || (r.First == after.Time && string.Compare(r.Code, page.AfterKey) > 0)
            );
        }

        var slice = regions.OrderBy(r => r.First).ThenBy(r => r.Code).Take(page.Limit);
        var query =
            from item in slice
            join region in db.Regions on item.Code equals region.Code
            orderby item.First, item.Code
            select new RegionCount(
                new RegionRow(region.Id, region.Code, region.Name, region.CountryCode),
                item.Count,
                item.FirstId,
                item.First
            );
        return [.. await query.ToArrayAsync(cancellationToken)];
    }

    public async Task<ImmutableArray<ObserverCount>> ReadObserversAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = WithPath(Evidence(db, page));
        if (page.After is { } after)
        {
            rows = rows.Where(r => r.ObserverId.CompareTo(after.Id) > 0);
        }

        var slice = rows.GroupBy(r => r.ObserverId)
            .Select(g => new
            {
                Id = g.Key,
                Count = g.LongCount(),
                Repeats = g.LongCount(r => r.Key != Unknown)
                    - g.Where(r => r.Key != Unknown).Select(r => r.Key).Distinct().LongCount(),
            })
            .OrderBy(r => r.Id)
            .Take(page.Limit);
        var query =
            from item in slice
            join observer in db.Observers on item.Id equals observer.Id
            orderby observer.Id
            select new ObserverCount(
                new ObserverRow(
                    observer.Id,
                    observer.PublicKey,
                    observer.Name,
                    observer.ModifiedAt,
                    observer.LastOnlineAt,
                    observer.LastStatusAt,
                    observer.OnlineSince,
                    observer.StatusRegionCode,
                    observer.FirmwareVersion,
                    observer.HardwareModel,
                    observer.ClientVersion,
                    observer.DeviceUptimeSeconds
                ),
                item.Count,
                item.Repeats
            );
        return [.. await query.ToArrayAsync(cancellationToken)];
    }

    public async Task<ImmutableArray<ReceptionEvidence>> ReadReceptionsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var rows = WithPath(Evidence(db, page));
        if (page.PathKey is { } path)
        {
            rows = rows.Where(r => r.Key == path);
        }

        // An exact lookup must still count repeats against the entire evidence scope.
        var slice = page.ReceptionId is { } id ? rows.Where(r => r.Id == id) : rows;
        if (page.After is { } after)
        {
            slice = slice.Where(r =>
                string.Compare(r.Key, page.AfterKey) > 0
                || (
                    r.Key == page.AfterKey
                    && EF.Functions.GreaterThan(
                        ValueTuple.Create(r.Time, r.Id),
                        ValueTuple.Create(after.Time, after.Id)
                    )
                )
            );
        }

        var keys = await slice
            .OrderBy(r => r.Key)
            .ThenBy(r => r.Time)
            .ThenBy(r => r.Id)
            .Take(page.Limit)
            .ToArrayAsync(cancellationToken);
        if (keys.Length == 0)
        {
            return [];
        }

        var ids = keys.Select(k => k.Id).ToArray();
        var receptions = await db
            .MeshPacketReceptions.Where(r => ids.Contains(r.Id))
            .Select(ReceptionReadManager.Reception)
            .ToDictionaryAsync(r => r.Id, cancellationToken);
        var matches = page.Full
            ? await Matching(db, page.Filter)
                .Where(r => ids.Contains(r.Id))
                .Select(r => r.Id)
                .ToHashSetAsync(cancellationToken)
            : null;
        // Count and identify the first hearing across the whole scope, not the current page.
        var observers = keys.Select(k => k.ObserverId).Distinct().ToArray();
        var paths = keys.Select(k => k.Key).Distinct().ToArray();
        var stats = await rows.Where(r =>
                r.Key != Unknown && observers.Contains(r.ObserverId) && paths.Contains(r.Key)
            )
            .GroupBy(r => new { r.ObserverId, r.Key })
            .Select(g => new
            {
                g.Key,
                Count = g.LongCount(),
                First = g.OrderBy(r => r.Time).ThenBy(r => r.Id).Select(r => r.Id).First(),
            })
            .ToDictionaryAsync(r => (r.Key.ObserverId, r.Key.Key), cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        var term = page.Filter.Search?.Term;
        return
        [
            .. keys.Select(key =>
            {
                var row = receptions[key.Id];
                var packet = row.Details!.Packet!;
                var match = matches == null || matches.Contains(key.Id);
                var wire =
                    term != null
                    && (
                        term.Equals(packet.DisplayAlias, StringComparison.OrdinalIgnoreCase)
                        || term == packet.ShortHash
                        || term.Equals(
                            Convert.ToHexString(packet.PacketHash),
                            StringComparison.OrdinalIgnoreCase
                        )
                    );
                var detail = key.Key == Unknown ? null : stats[(key.ObserverId, key.Key)];
                return new ReceptionEvidence(
                    row,
                    key.Key,
                    match,
                    wire,
                    detail != null && detail.First != key.Id,
                    detail?.Count
                );
            }),
        ];
    }
}
