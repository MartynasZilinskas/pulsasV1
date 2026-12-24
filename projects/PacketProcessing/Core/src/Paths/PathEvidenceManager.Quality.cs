using System.Data;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class PathEvidenceManager
{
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
        var floods = ReceptionPredicates.FloodHistory(
            ReceptionPredicates.Apply(db.EligibleReceptions, [], [], [], window.From, window.To)
        );
        var options = await floods
            .Select(r => new { r.RegionCode, r.ObserverId })
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var selected = ReceptionPredicates.Apply(
            floods,
            window.ObserverIds,
            window.RegionCodes,
            window.PacketTypes,
            null,
            null
        );
        var minimum = policy.MinimumBytes;
        var catalogue = await CatalogueAsync(db, cancellationToken);
        var collisions = catalogue
            .Where(g => g.Count() > 1)
            .ToDictionary(g => g.Key, _ => new Ambiguity());
        var widths = new SortedDictionary<int, Counts>();
        await CountQualityAsync(
            db,
            selected,
            minimum,
            (_, width) =>
            {
                if (!widths.TryGetValue(width, out var counts))
                {
                    widths[width] = counts = new();
                }
                return counts;
            },
            hop =>
            {
                var prefix = hop.Prefix.ToLowerInvariant();
                if (!collisions.TryGetValue(prefix, out var affected))
                {
                    collisions[prefix] = affected = new();
                }
                affected.Count++;
                affected.Candidates.UnionWith(hop.Candidates.Select(c => c.NodeId));
            },
            cancellationToken
        );
        await snapshot.CommitAsync(cancellationToken);
        return new(
            [.. widths.Select(p => p.Value.Build(p.Key))],
            [.. options.Select(r => r.RegionCode).Distinct().Order(StringComparer.Ordinal)],
            [.. options.Select(r => r.ObserverId).Distinct().Order()],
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

    internal static async Task CountQualityAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> selected,
        int minimum,
        Func<Guid, int, Counts> group,
        Action<IReceptionReadManager.HopSummary>? ambiguous,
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
                Width = (int)p.PathPrefixWidth,
                Count = header & 63,
                Rejected = p.Content.AdvertRejection != null,
                Unsupported = p.PathPrefixWidth > 3
                    || p.Content.PayloadVersion != MeshCorePacket.SupportedPayloadVersion,
                Pending = a == null,
                Result = p.PathPrefixWidth >= minimum
                && p.PathPrefixWidth <= 3
                && a != null
                && AssessmentSnapshotText.ByteLength(AssessmentSnapshotText.FromJsonb(a.Result))
                    <= ReceptionReadManager.MaximumAssessmentBytes
                    ? AssessmentSnapshotText.FromJsonb(a.Result)
                    : null,
            };
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var counts = group(row.ObserverId, row.Width);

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
                        )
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
                    if (hop.Outcome != PathHopOutcome.Ambiguous)
                    {
                        continue;
                    }
                    ambiguous?.Invoke(hop);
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
