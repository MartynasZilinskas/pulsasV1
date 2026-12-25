using System.Data;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager
{
    internal static async Task<List<Instant>> CoveredLinkHoursAsync(
        TrackingDbContext db,
        Instant from,
        Instant to,
        int minimum,
        CancellationToken cancellationToken
    )
    {
        var width = Duration.FromHours(1);
        var hours = TrafficCoverage
            .Complete(db)
            .Where(h =>
                h.Start >= from
                && h.Start + width <= to
                && h.MinimumHopPrefixBytes == minimum
                && h.LinksCompletedAt != null
                && !db.TrafficPruningHours.Any(p => p.Start == h.Start)
            );
        if (db.HistoryStart is { } cutoff)
        {
            hours = hours.Where(h => h.Start >= cutoff);
        }
        return
        [
            .. await hours
                .Select(h => h.Start)
                .OrderBy(start => start)
                .ToArrayAsync(cancellationToken),
        ];
    }

    internal static Task<Dictionary<Guid, Guid>> ListenersAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    ) =>
        (
            from observer in db.Observers
            join node in db.MeshNodes on observer.PublicKey equals node.PublicKey
            select new { observer.Id, NodeId = node.Id }
        ).ToDictionaryAsync(row => row.Id, row => row.NodeId, cancellationToken);

    // Both readers fall back to raw evidence for the parts of the window that no
    // completed hour covers, using one query when the gaps are numerous.
    private static async Task ReadRawRangesAsync(
        TrackingDbContext db,
        Instant from,
        Instant to,
        List<Instant> covered,
        Func<IQueryable<MeshPacketReception>, Task> read,
        CancellationToken cancellationToken
    )
    {
        var uncovered = Uncovered(from, to, covered).ToArray();
        if (uncovered.Length > MaximumRangeQueries)
        {
            await read(ExcludingCovered(db, from, to, covered));
            return;
        }
        foreach (var (lower, upper) in uncovered)
        {
            await read(ReceptionPredicates.Apply(db.EligibleReceptions, [], [], [], lower, upper));
        }
    }

    // Only the selected node's rows can contribute, so the read is filtered before
    // transmission instead of loading every link of the covered hours.
    private static async Task MergeCoveredLinksAsync(
        TrackingDbContext db,
        List<Instant> covered,
        Guid node,
        HashSet<Guid> restricted,
        Dictionary<string, Guid> unique,
        Dictionary<Direction, Accumulator> links,
        CancellationToken cancellationToken
    )
    {
        if (covered.Count == 0)
        {
            return;
        }
        var starts = covered.ToArray();
        var listeners = await ListenersAsync(db, cancellationToken);
        var nodeListeners = listeners
            .Where(pair => pair.Value == node)
            .Select(pair => pair.Key)
            .ToArray();
        var nodePrefixes = unique
            .Where(pair => pair.Value == node)
            .Select(pair => Convert.FromHexString(pair.Key))
            .ToArray();
        var rows = await db
            .LinkTrafficHours.AsNoTracking()
            .Where(row =>
                starts.Contains(row.Start)
                && (
                    row.FromNodeId == node
                    || row.ToNodeId == node
                    || (row.ListenerId != null && nodeListeners.Contains(row.ListenerId.Value))
                    || (
                        row.Evidence == LinkEvidenceKind.AdvertFirstHop
                        && row.FirstHopPrefix != null
                        && nodePrefixes.Contains(row.FirstHopPrefix)
                    )
                )
            )
            .ToArrayAsync(cancellationToken);
        foreach (var row in rows)
        {
            var direction = Resolve(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                restricted,
                unique,
                listeners
            );
            if (direction is not { } resolved)
            {
                continue;
            }
            if (resolved.From != node && resolved.To != node)
            {
                continue;
            }
            if (!links.TryGetValue(resolved, out var accumulator))
            {
                links[resolved] = accumulator = new();
            }
            accumulator.Include(row);
        }
    }

    internal static Direction? Resolve(
        Guid from,
        Guid? to,
        Guid? listener,
        LinkEvidenceKind evidence,
        byte[]? firstHop,
        HashSet<Guid> restricted,
        Dictionary<string, Guid> unique,
        Dictionary<Guid, Guid> listeners
    )
    {
        if (restricted.Contains(from))
        {
            return null;
        }
        Guid? destination;
        switch (evidence)
        {
            case LinkEvidenceKind.DirectAdvert:
                destination =
                    listener is { } heardBy && listeners.TryGetValue(heardBy, out var receiver)
                        ? receiver
                        : null;
                break;
            case LinkEvidenceKind.AdvertFirstHop:
                if (
                    firstHop is not { } prefix
                    || !unique.TryGetValue(Convert.ToHexStringLower(prefix), out var first)
                )
                {
                    return null;
                }
                destination = first;
                break;
            case LinkEvidenceKind.ConsecutiveHops:
                destination = to;
                break;
            default:
                return null;
        }
        if (from == destination || (destination is { } target && restricted.Contains(target)))
        {
            return null;
        }
        return new(
            from,
            destination,
            listener,
            evidence switch
            {
                LinkEvidenceKind.DirectAdvert => Evidence.DirectAdvert,
                LinkEvidenceKind.AdvertFirstHop => Evidence.AdvertFirstHop,
                LinkEvidenceKind.ConsecutiveHops => Evidence.ConsecutiveHops,
                _ => throw new InvalidOperationException("Unknown stored link evidence."),
            }
        );
    }

    private record SummaryDirection(
        Guid From,
        Guid? To,
        Guid? Listener,
        Evidence Kind,
        string? Prefix
    );

    // Accumulates one directed link from raw hearings and, when reading a covered
    // hour, from the stored per-hour sums. Reception identity deduplicates repeated
    // evidence, while stored rows already carry distinct counts.
    private class Accumulator
    {
        private readonly HashSet<Guid> receptions = [];
        private readonly HashSet<Instant> hours = [];
        private readonly HashSet<LocalDate> days = [];
        private long summarizedReceptions;
        private Instant first = Instant.MaxValue;
        private Instant last = Instant.MinValue;
        private double snr;
        private long snrCount;
        private long rssi;
        private long rssiCount;

        public void Record(Hearing row, bool direct)
        {
            if (!receptions.Add(row.Reception))
            {
                return;
            }
            first = Instant.Min(first, row.At);
            last = Instant.Max(last, row.At);
            hours.Add(HistoryRetention.Hour(row.At));
            days.Add(row.At.InUtc().Date);
            if (direct && row.Snr is { } noise)
            {
                snr += noise;
                snrCount++;
            }
            if (direct && row.Rssi is { } strength)
            {
                rssi += strength;
                rssiCount++;
            }
        }

        public void Include(LinkTrafficHour row)
        {
            summarizedReceptions += row.Receptions;
            first = Instant.Min(first, row.FirstAt);
            last = Instant.Max(last, row.LastAt);
            hours.Add(row.Start);
            days.Add(row.Start.InUtc().Date);
            snr += row.SnrSum;
            snrCount += row.SnrCount;
            rssi += row.RssiSum;
            rssiCount += row.RssiCount;
        }

        public Link BuildLink(Direction key, bool reciprocal) =>
            new(
                key.From,
                Option.FromNullable(key.To),
                Option.FromNullable(key.Listener),
                key.Kind,
                first,
                last,
                hours.Count,
                days.Count,
                receptions.Count + summarizedReceptions,
                snrCount == 0 ? Option<double>.None : snr / snrCount,
                rssiCount == 0 ? Option<double>.None : (double)rssi / rssiCount,
                snrCount,
                rssiCount,
                reciprocal
            );

        public LinkTrafficHour BuildHour(Instant start, SummaryDirection direction) =>
            new()
            {
                Id = Guid.CreateVersion7(),
                Start = start,
                FromNodeId = direction.From,
                ToNodeId = direction.To,
                ListenerId = direction.Listener,
                Evidence = direction.Kind switch
                {
                    Evidence.DirectAdvert => LinkEvidenceKind.DirectAdvert,
                    Evidence.AdvertFirstHop => LinkEvidenceKind.AdvertFirstHop,
                    Evidence.ConsecutiveHops => LinkEvidenceKind.ConsecutiveHops,
                    _ => throw new InvalidOperationException("Unknown link evidence."),
                },
                FirstHopPrefix = direction.Prefix is null
                    ? null
                    : Convert.FromHexString(direction.Prefix),
                FirstAt = first,
                LastAt = last,
                Receptions = receptions.Count,
                SnrSum = snr,
                SnrCount = snrCount,
                RssiSum = rssi,
                RssiCount = rssiCount,
            };
    }

    internal static async Task<List<LinkTrafficHour>> SummarizeLinksAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> arrivals,
        Instant start,
        int minimum,
        CancellationToken cancellationToken
    )
    {
        var restricted = await RestrictedAsync(db, cancellationToken);
        var summaries = new Dictionary<SummaryDirection, Accumulator>();
        var adverts = Adverts(db, arrivals, restricted);
        await foreach (
            var advert in adverts.AsAsyncEnumerable().WithCancellation(cancellationToken)
        )
        {
            if (advert.Prefix is null)
            {
                Add(
                    new(advert.From, null, advert.Row.Observer, Evidence.DirectAdvert, null),
                    advert.Row,
                    true
                );
            }
            else
            {
                if (advert.Prefix.Length < minimum)
                {
                    continue;
                }
                Add(
                    new(
                        advert.From,
                        null,
                        null,
                        Evidence.AdvertFirstHop,
                        Convert.ToHexStringLower(advert.Prefix)
                    ),
                    advert.Row,
                    false
                );
            }
        }
        var hopArrivals = arrivals.Where(r => r.Packet!.PathPrefixWidth >= minimum);
        var adjacent = Adjacent(db, hopArrivals, restricted);
        await foreach (var edge in adjacent.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            Add(new(edge.From, edge.To, null, Evidence.ConsecutiveHops, null), edge.Row, false);
        }
        return [.. summaries.Select(pair => pair.Value.BuildHour(start, pair.Key))];

        void Add(SummaryDirection direction, Hearing row, bool direct)
        {
            if (direction.From == direction.To)
            {
                return;
            }
            if (!summaries.TryGetValue(direction, out var summary))
            {
                summaries[direction] = summary = new();
            }
            summary.Record(row, direct);
        }
    }
}
