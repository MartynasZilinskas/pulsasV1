using Microsoft.EntityFrameworkCore;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public static class ResolvedHopProjection
{
    // Explicit repair only. Replace one page atomically without rematching the catalogue.
    public static async Task RebuildAsync(TrackingDbContext db, CancellationToken cancellationToken)
    {
        Guid? after = null;
        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                cancellationToken
            );
            await IdentityGate.AcquireAsync(db, true, cancellationToken);
            var pending = db.ReceptionPathAssessments.AsNoTracking();
            if (after is { } cursor)
            {
                pending = pending.Where(a => a.ReceptionId.CompareTo(cursor) > 0);
            }
            var page = await pending
                .OrderBy(a => a.ReceptionId)
                .Select(a => new
                {
                    a.ReceptionId,
                    a.Result,
                    a.Reception.Packet!.PathPrefixWidth,
                    a.Reception.Packet.PathPrefixes,
                })
                .Take(100)
                .ToArrayAsync(cancellationToken);
            if (page.Length == 0)
            {
                return;
            }
            var ids = page.Select(a => a.ReceptionId).ToArray();
            var projected = new List<ResolvedHop>();
            foreach (var row in page)
            {
                var summary = PathAssessmentSnapshot.Read(
                    row.Result,
                    row.PathPrefixWidth,
                    row.PathPrefixes
                );
                projected.AddRange(Select(row.ReceptionId, summary));
            }
            var nodeIds = projected.Select(h => h.NodeId).Distinct().ToArray();
            var retained = await db
                .MeshNodes.Where(n => nodeIds.Contains(n.Id))
                .Select(n => n.Id)
                .ToHashSetAsync(cancellationToken);
            await db
                .ResolvedHops.Where(h => ids.Contains(h.ReceptionId))
                .ExecuteDeleteAsync(cancellationToken);
            db.ResolvedHops.AddRange(projected.Where(h => retained.Contains(h.NodeId)));
            await TrafficCoverage.InvalidateAsync(
                db.MeshPacketReceptions.Where(r => ids.Contains(r.Id)),
                cancellationToken
            );
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
            after = ids[^1];
        }
    }

    internal static IEnumerable<ResolvedHop> Select(Guid receptionId, AssessmentSummary assessment)
    {
        if (
            assessment.PathKind != PathAssessmentKind.FloodHistory
            || assessment.Status
                is not (PathAssessmentStatus.Partial or PathAssessmentStatus.Resolved)
        )
        {
            yield break;
        }
        foreach (var hop in assessment.Hops)
        {
            if (hop.Outcome != PathHopOutcome.Resolved || hop.Width is < 1 or > 3)
            {
                continue;
            }
            var selected = hop.Candidates.SingleOrDefault(candidate => candidate.Selected);
            if (selected is { Confidence: PathCandidateConfidence.Strong })
            {
                yield return new ResolvedHop
                {
                    NodeId = selected.NodeId,
                    ReceptionId = receptionId,
                    Position = checked((short)hop.Position),
                };
            }
        }
    }
}
