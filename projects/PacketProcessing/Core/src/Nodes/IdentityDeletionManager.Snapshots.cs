using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;

namespace Pulsas.PacketProcessing.Core.Nodes;

public partial class IdentityDeletionManager
{
    private static async Task InspectSnapshotsAsync(
        TrackingDbContext db,
        Plan plan,
        CancellationToken cancellationToken
    )
    {
        // Retire support credited to the affected observations themselves. A deleted
        // reporter of a forwarded advert is not necessarily an endpoint: match the
        // retained advertiser and the first-hop prefix instead of the reporter key.
        var affected = await (
            from observation in db.NeighbourObservations
            join advertiser in db.MeshNodes on observation.AdvertiserNodeId equals advertiser.Id
            join observer in db.Observers on observation.ObserverId equals observer.Id
            where plan.Observations.Contains(observation.Id)
            select new
            {
                Advertiser = advertiser.PublicKey,
                DirectEndpoint = observation.FirstHopPrefix == null
                    ? observer.PublicKey
                    : (byte[]?)null,
                observation.FirstHopPrefix,
            }
        )
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var direct = affected
            .Where(row => row.FirstHopPrefix is null)
            .Select(row =>
                (
                    From: Convert.ToHexStringLower(row.Advertiser),
                    To: Convert.ToHexStringLower(row.DirectEndpoint!)
                )
            )
            .ToHashSet();
        var forwarded = affected
            .Where(row => row.FirstHopPrefix is not null)
            .GroupBy(row => Convert.ToHexStringLower(row.Advertiser), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(row => Convert.ToHexStringLower(row.FirstHopPrefix!))
                        .ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal
            );
        bool Affected(PathNeighbourSupport support)
        {
            if (plan.Matches(support.FromKey) || plan.Matches(support.ToKey))
            {
                return true;
            }
            if (support.Basis == PathNeighbourSupportBasis.AdvertToObserver)
            {
                return direct.Contains((support.FromKey, support.ToKey));
            }
            if (!forwarded.TryGetValue(support.FromKey, out var prefixes))
            {
                return false;
            }
            // Path widths are at most three bytes; probe each hex prefix length.
            return prefixes.Contains(support.ToKey[..2])
                || prefixes.Contains(support.ToKey[..4])
                || prefixes.Contains(support.ToKey[..6]);
        }
        var snapshots = db
            .ReceptionPathAssessments.AsNoTracking()
            .Where(a => !plan.Receptions.Contains(a.ReceptionId))
            .Select(a => new
            {
                a.ReceptionId,
                a.Result,
                a.Reception.Packet!.PathPrefixWidth,
                a.Reception.Packet.PathPrefixes,
            });
        await foreach (var row in snapshots.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var result = PathAssessmentSnapshot.Restore(
                row.Result,
                row.PathPrefixWidth,
                row.PathPrefixes
            );
            var revised = result.Hops.Select(hop => Redact(hop, plan, Affected)).ToImmutableArray();
            if (!result.Hops.SequenceEqual(revised))
            {
                plan.Revisions[row.ReceptionId] = result with
                {
                    Hops = revised,
                    Status = PathAssessmentManager.GetStatus(revised),
                };
            }
        }
    }

    private static PathHopAssessment Redact(
        PathHopAssessment hop,
        Plan plan,
        Func<PathNeighbourSupport, bool> affected
    )
    {
        var candidates = ImmutableArray.CreateBuilder<PathCandidateAssessment>();
        foreach (var candidate in hop.Candidates)
        {
            if (candidate.NodeId == plan.Node || plan.Matches(candidate.PublicKey))
            {
                continue;
            }
            var supports = candidate.Supports.Where(s => !affected(s)).ToImmutableArray();
            candidates.Add(
                supports.Length == candidate.Supports.Length ? candidate
                : !supports.IsEmpty ? candidate with { Supports = supports }
                : candidate with
                {
                    Supports = [],
                    Reasons = candidate.Reasons.Remove(PathCandidateReason.NeighbourSupport),
                    Confidence = PathCandidateConfidence.Weak,
                    Selected = false,
                }
            );
        }
        if (hop.Candidates.SequenceEqual(candidates))
        {
            return hop;
        }
        // A removed alternative never promotes a surviving candidate.
        return hop with
        {
            Candidates = candidates.ToImmutable(),
            Outcome =
                candidates.Any(c => c.Selected) ? PathHopOutcome.Resolved
                : candidates.Count == 0 ? PathHopOutcome.Unknown
                : candidates.Count > 1 ? PathHopOutcome.Ambiguous
                : PathHopOutcome.Unresolved,
        };
    }

    private static async Task RewriteAsync(
        TrackingDbContext db,
        Plan plan,
        CancellationToken cancellationToken
    )
    {
        foreach (var (id, result) in plan.Revisions)
        {
            var summary = PathAssessmentSnapshot.Summarize(result);
            var json = PathAssessmentSnapshot.Write(summary);
            await db
                .ReceptionPathAssessments.Where(a => a.ReceptionId == id)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.Result, json), cancellationToken);
            var surviving = ResolvedHopProjection
                .Select(id, summary)
                .Select(h => h.Position)
                .ToArray();
            await db
                .ResolvedHops.Where(h => h.ReceptionId == id && !surviving.Contains(h.Position))
                .ExecuteDeleteAsync(cancellationToken);
        }
    }
}
