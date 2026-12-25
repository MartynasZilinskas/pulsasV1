using Microsoft.EntityFrameworkCore;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public static class ResolvedHopProjection
{
    // Setup uses a dedicated context. Claim and replace one page atomically, including
    // completed assessments that have no matching hops. Never re-run catalogue matching.
    public static async Task BackfillAsync(
        TrackingDbContext db,
        bool rebuild,
        CancellationToken cancellationToken
    )
    {
        Guid? after = null;
        while (true)
        {
            var pending = db.ReceptionPathAssessments.Where(a =>
                a.SummaryStored && (rebuild || !a.HopsProjected)
            );
            if (after is { } cursor)
            {
                pending = pending.Where(a => a.ReceptionId.CompareTo(cursor) > 0);
            }
            var ids = await pending
                .OrderBy(a => a.ReceptionId)
                .Select(a => a.ReceptionId)
                .Take(100)
                .ToArrayAsync(cancellationToken);
            if (ids.Length == 0)
            {
                return;
            }
            await using var transaction = await db.Database.BeginTransactionAsync(
                cancellationToken
            );
            await IdentityGate.AcquireAsync(db, false, cancellationToken);
            var page = pending.Where(a => ids.Contains(a.ReceptionId));
            var claimed = await page.ExecuteUpdateAsync(
                update => update.SetProperty(a => a.HopsProjected, true),
                cancellationToken
            );
            if (claimed != ids.Length)
            {
                // Another setup or expiry changed the batch. Roll back and reselect.
                continue;
            }

            var projected = new List<ResolvedHop>();
            await foreach (
                var row in db
                    .ReceptionPathAssessments.AsNoTracking()
                    .Where(a => ids.Contains(a.ReceptionId))
                    .Select(a => new { a.ReceptionId, a.Result })
                    .AsAsyncEnumerable()
                    .WithCancellation(cancellationToken)
            )
            {
                projected.AddRange(
                    Select(row.ReceptionId, PathAssessmentSnapshot.Read(row.Result))
                );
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
                    Width = (short)hop.Width,
                };
            }
        }
    }
}
