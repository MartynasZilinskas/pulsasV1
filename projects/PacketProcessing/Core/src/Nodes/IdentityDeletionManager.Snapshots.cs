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
        var snapshots = db
            .ReceptionPathAssessments.AsNoTracking()
            .Where(a => !plan.Receptions.Contains(a.ReceptionId));
        await foreach (var row in snapshots.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var result = PathAssessmentSnapshot.Restore(row.Result);
            var revised = result.Hops.Select(hop => Redact(hop, plan)).ToImmutableArray();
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

    private static PathHopAssessment Redact(PathHopAssessment hop, Plan plan)
    {
        var candidates = ImmutableArray.CreateBuilder<PathCandidateAssessment>();
        foreach (var candidate in hop.Candidates)
        {
            if (candidate.NodeId == plan.Node || plan.Matches(candidate.PublicKey))
            {
                continue;
            }
            var supports = candidate
                .Supports.Where(s =>
                    !plan.Matches(s.FromKey)
                    && !plan.Matches(s.ToKey)
                    && !plan.Receptions.Contains(s.SourceReceptionId)
                    && !plan.Observations.Contains(s.ObservationId)
                    && !plan.Contents.Contains(s.SourceContentId)
                    && !plan.Packets.Contains(s.SourcePacketId)
                )
                .ToImmutableArray();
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
            var json = PathAssessmentSnapshot.Write(result);
            await db
                .ReceptionPathAssessments.Where(a => a.ReceptionId == id)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.Result, json), cancellationToken);
            var surviving = ResolvedHopProjection
                .Select(id, PathAssessmentSnapshot.Summarize(result))
                .Select(h => h.Position)
                .ToArray();
            await db
                .ResolvedHops.Where(h => h.ReceptionId == id && !surviving.Contains(h.Position))
                .ExecuteDeleteAsync(cancellationToken);
        }
    }
}
