using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager
{
    // A sparse window has one uncovered range per gap. Past this many ranges the
    // saved hours are subtracted inside a single query instead of per gap.
    private const int MaximumRangeQueries = 3;

    public async Task<Quality> ReadQualityAsync(
        TrafficWindow window,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var minimum = policy.MinimumBytes;
        var from = ReceptionPredicates.StoredBoundary(window.From);
        var to = ReceptionPredicates.StoredBoundary(window.To);
        var catalogue = await CatalogueAsync(db, policy.MinimumBytes, cancellationToken);
        var collisions = catalogue
            .Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, _ => new Ambiguity());
        var widths = new SortedDictionary<int, Counts>();
        var regions = new SortedSet<string>(StringComparer.Ordinal);
        var observers = new SortedSet<Guid>();
        var covered = await ReadCoveredAsync(
            db,
            window,
            from,
            to,
            minimum,
            widths,
            regions,
            observers,
            collisions,
            cancellationToken
        );
        var uncovered = Uncovered(from, to, covered).ToArray();
        if (uncovered.Length > MaximumRangeQueries)
        {
            await ReadRawAsync(
                db,
                window,
                from,
                to,
                covered,
                minimum,
                widths,
                regions,
                observers,
                collisions,
                cancellationToken
            );
        }
        else
        {
            foreach (var (lower, upper) in uncovered)
            {
                await ReadRawAsync(
                    db,
                    window,
                    lower,
                    upper,
                    null,
                    minimum,
                    widths,
                    regions,
                    observers,
                    collisions,
                    cancellationToken
                );
            }
        }
        await snapshot.CommitAsync(cancellationToken);
        return new(
            [.. widths.Select(p => p.Value.Build(p.Key))],
            [.. regions],
            [.. observers],
            [
                .. collisions
                    .OrderBy(p => p.Key.Length)
                    .ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new Collision(
                        p.Key.Length / 2,
                        p.Key,
                        p.Value.Count,
                        [.. p.Value.Candidates.Order()],
                        [.. catalogue[p.Key].Order()]
                    )),
            ],
            minimum
        );
    }

    private static async Task<List<Instant>> ReadCoveredAsync(
        TrackingDbContext db,
        TrafficWindow window,
        Instant from,
        Instant to,
        int minimum,
        SortedDictionary<int, Counts> widths,
        SortedSet<string> regions,
        SortedSet<Guid> observers,
        Dictionary<string, Ambiguity> collisions,
        CancellationToken cancellationToken
    )
    {
        var covered = new List<Instant>();
        if (!window.PacketTypes.IsEmpty || from >= to)
        {
            return covered;
        }
        var width = Duration.FromHours(1);
        var hours = TrafficCoverage
            .Complete(db)
            .Where(h =>
                h.Start >= from
                && h.Start + width <= to
                && h.MinimumHopPrefixBytes == minimum
                && !db.TrafficPruningHours.Any(p => p.Start == h.Start)
                && !db.ObserverTrafficHours.Any(o => o.Start == h.Start && o.QualityDetail == null)
            );
        if (db.HistoryStart is { } cutoff)
        {
            hours = hours.Where(h => h.Start >= cutoff);
        }
        var starts = await hours
            .Select(h => h.Start)
            .OrderBy(start => start)
            .ToArrayAsync(cancellationToken);
        if (starts.Length == 0)
        {
            return covered;
        }
        var details = await db
            .ObserverTrafficHours.Where(row => starts.Contains(row.Start))
            .OrderBy(row => row.Start)
            .Select(row => new
            {
                row.Start,
                row.ObserverId,
                row.QualityDetail,
            })
            .ToArrayAsync(cancellationToken);
        var byStart = details.ToLookup(row => row.Start);
        foreach (var start in starts)
        {
            var parsed = new List<(Guid ObserverId, PathQualityDetail.Detail Detail)>();
            var valid = true;
            foreach (var row in byStart[start])
            {
                if (!PathQualityDetail.TryRead(row.QualityDetail, minimum, out var detail))
                {
                    valid = false;
                    break;
                }
                parsed.Add((row.ObserverId, detail));
            }
            if (!valid)
            {
                continue;
            }
            covered.Add(start);
            foreach (var (observerId, detail) in parsed)
            {
                if (!detail.Regions.IsEmpty)
                {
                    observers.Add(observerId);
                }
                foreach (var region in detail.Regions)
                {
                    regions.Add(region.Code);
                    var selectedObserver =
                        window.ObserverIds.IsEmpty || window.ObserverIds.Contains(observerId);
                    var selectedRegion =
                        window.RegionCodes.IsEmpty || window.RegionCodes.Contains(region.Code);
                    if (!selectedObserver || !selectedRegion)
                    {
                        continue;
                    }
                    foreach (var row in region.Widths)
                    {
                        CountsFor(widths, row.Width).Merge(row);
                    }
                    foreach (var item in region.Ambiguous)
                    {
                        MergeCollision(collisions, item.Prefix, item.Count, item.CandidateIds);
                    }
                }
            }
        }
        return covered;
    }

    private static async Task ReadRawAsync(
        TrackingDbContext db,
        TrafficWindow window,
        Instant lower,
        Instant upper,
        List<Instant>? covered,
        int minimum,
        SortedDictionary<int, Counts> widths,
        SortedSet<string> regions,
        SortedSet<Guid> observers,
        Dictionary<string, Ambiguity> collisions,
        CancellationToken cancellationToken
    )
    {
        var floods = ReceptionPredicates.FloodHistory(
            ReceptionPredicates.Apply(db.EligibleReceptions, [], [], [], lower, upper)
        );
        if (covered is not null)
        {
            var width = Duration.FromHours(1);
            var starts = covered.ToArray();
            floods = floods.Where(r =>
                !starts.Contains(ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
            );
        }
        var options = await floods
            .Select(r => new { r.RegionCode, r.ObserverId })
            .Distinct()
            .ToArrayAsync(cancellationToken);
        regions.UnionWith(options.Select(row => row.RegionCode));
        observers.UnionWith(options.Select(row => row.ObserverId));
        var selected = ReceptionPredicates.Apply(
            floods,
            window.ObserverIds,
            window.RegionCodes,
            window.PacketTypes,
            null,
            null
        );
        await CountQualityAsync(
            db,
            selected,
            minimum,
            (_, _, width) => CountsFor(widths, width),
            (_, _, hop) =>
                MergeCollision(
                    collisions,
                    hop.Prefix.ToLowerInvariant(),
                    1,
                    hop.Candidates.Select(candidate => candidate.NodeId)
                ),
            null,
            cancellationToken
        );
    }

    private static IEnumerable<(Instant Lower, Instant Upper)> Uncovered(
        Instant from,
        Instant to,
        List<Instant> covered
    )
    {
        var width = Duration.FromHours(1);
        var cursor = from;
        foreach (var start in covered)
        {
            if (start > cursor)
            {
                yield return (cursor, start);
            }
            cursor = start + width;
        }
        if (cursor < to)
        {
            yield return (cursor, to);
        }
    }

    private static Counts CountsFor(SortedDictionary<int, Counts> widths, int width)
    {
        if (!widths.TryGetValue(width, out var counts))
        {
            widths[width] = counts = new();
        }
        return counts;
    }

    private static void MergeCollision(
        Dictionary<string, Ambiguity> collisions,
        string prefix,
        long count,
        IEnumerable<Guid> candidates
    )
    {
        if (!collisions.TryGetValue(prefix, out var affected))
        {
            collisions[prefix] = affected = new();
        }
        affected.Count += count;
        affected.Candidates.UnionWith(candidates);
    }

    internal static async Task CountQualityAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> selected,
        int minimum,
        Func<Guid, string, int, Counts> group,
        Action<Guid, string, IReceptionReadManager.HopSummary>? ambiguous,
        Action<Guid, string, string>? missing,
        CancellationToken cancellationToken
    )
    {
        var restricted = await db
            .RestrictedNodes.Select(n => n.Id)
            .ToHashSetAsync(cancellationToken);
        var rows =
            from r in selected
            join p in db.MeshPackets on r.PacketId equals p.Id
            join a in db.ReceptionPathAssessments on r.Id equals a.ReceptionId into saved
            from a in saved.DefaultIfEmpty()
            let header = p.RouteType == RouteType.TransportFlood
                ? (int)p.RawPacket[5]
                : (int)p.RawPacket[1]
            where (header & 63) > 0
            select new
            {
                r.ObserverId,
                r.RegionCode,
                Width = (int)p.PathPrefixWidth,
                p.PathPrefixes,
                Count = header & 63,
                Rejected = p.Content.AdvertRejection != null,
                Unsupported = p.PathPrefixWidth > 3
                    || p.Content.PayloadVersion != MeshCorePacket.SupportedPayloadVersion,
                Pending = a == null,
                Result = p.PathPrefixWidth >= minimum && p.PathPrefixWidth <= 3 && a != null
                    ? AssessmentSnapshotText.FromJsonb(a.Result)
                    : null,
            };
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var counts = group(row.ObserverId, row.RegionCode, row.Width);

            if (row.Rejected)
            {
                counts.Rejected += row.Count;
            }
            else if (row.Unsupported)
            {
                counts.Unsupported += row.Count;
            }
            else if (row.Width < minimum)
            {
                counts.Excluded += row.Count;
            }
            else if (row.Pending)
            {
                counts.Pending += row.Count;
            }
            else
            {
                var result = PathAssessmentSnapshot.Read(
                    row.Result
                        ?? throw new InvalidOperationException(
                            "Assessment exceeds the Gateway read limit."
                        ),
                    row.Width,
                    row.PathPrefixes
                );
                if (result.Hops.Length != row.Count)
                {
                    throw new InvalidOperationException(
                        "Assessment does not match the recorded path length."
                    );
                }
                foreach (var hop in result.Hops)
                {
                    if (hop.Candidates.Any(c => c.Selected && restricted.Contains(c.NodeId)))
                    {
                        counts.Excluded++;
                        continue;
                    }
                    counts.Record(hop.Outcome);
                    if (hop.Outcome is PathHopOutcome.Unknown or PathHopOutcome.Unresolved)
                    {
                        missing?.Invoke(row.ObserverId, row.RegionCode, hop.Prefix);
                    }
                    if (hop.Outcome != PathHopOutcome.Ambiguous)
                    {
                        continue;
                    }
                    ambiguous?.Invoke(row.ObserverId, row.RegionCode, hop);
                }
            }
        }
    }

    private class Ambiguity
    {
        public long Count { get; set; }
        public HashSet<Guid> Candidates { get; } = [];
    }

    internal class Counts
    {
        private readonly Dictionary<PathHopOutcome, long> outcomes =
            Enum.GetValues<PathHopOutcome>().ToDictionary(o => o, _ => 0L);
        public long Pending { get; set; }
        public long Excluded { get; set; }
        public long Unsupported { get; set; }
        public long Rejected { get; set; }

        public void Record(PathHopOutcome outcome) => outcomes[outcome]++;

        public void Merge(WidthQuality detail)
        {
            outcomes[PathHopOutcome.Resolved] += detail.Resolved;
            outcomes[PathHopOutcome.Ambiguous] += detail.Ambiguous;
            outcomes[PathHopOutcome.Unresolved] += detail.Unresolved;
            outcomes[PathHopOutcome.Unknown] += detail.Unknown;
            Pending += detail.Pending;
            Excluded += detail.Excluded;
            Unsupported += detail.Unsupported;
            Rejected += detail.Rejected;
        }

        public void Merge(Counts other)
        {
            foreach (var (outcome, count) in other.outcomes)
            {
                outcomes[outcome] += count;
            }
            Pending += other.Pending;
            Excluded += other.Excluded;
            Unsupported += other.Unsupported;
            Rejected += other.Rejected;
        }

        public WidthQuality Build(int width) =>
            new(
                width,
                outcomes[PathHopOutcome.Resolved],
                outcomes[PathHopOutcome.Ambiguous],
                outcomes[PathHopOutcome.Unresolved],
                outcomes[PathHopOutcome.Unknown],
                Pending,
                Excluded + outcomes[PathHopOutcome.PolicyExcluded],
                Unsupported,
                Rejected
            );
    }
}
