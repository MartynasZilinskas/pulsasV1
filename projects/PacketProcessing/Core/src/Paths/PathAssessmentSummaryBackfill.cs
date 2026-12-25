using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pulsas.Persistence;

namespace Pulsas.PacketProcessing.Core.Paths;

// One-time conversion of stored path assessments to the summary-only format.
// Rows marked SummaryStored are never revisited. Every page is claimed and
// replaced in its own transaction so an interrupted run resumes safely.
public static class PathAssessmentSummaryBackfill
{
    private const int PageSize = 20;

    public static async Task ConvertAsync(TrackingDbContext db, CancellationToken cancellationToken)
    {
        Guid? after = null;
        while (true)
        {
            var pending = db.ReceptionPathAssessments.Where(a => !a.SummaryStored);
            if (after is { } cursor)
            {
                pending = pending.Where(a => a.ReceptionId.CompareTo(cursor) > 0);
            }
            var ids = await pending
                .OrderBy(a => a.ReceptionId)
                .Select(a => a.ReceptionId)
                .Take(PageSize)
                .ToArrayAsync(cancellationToken);
            if (ids.Length == 0)
            {
                return;
            }
            await using var transaction = await db.Database.BeginTransactionAsync(
                cancellationToken
            );
            await IdentityGate.AcquireAsync(db, false, cancellationToken);
            // Stream the page and keep only converted text. The reader is closed
            // before the updates, so a large legacy row is never held alongside
            // its replacement or a later page.
            var converted = new List<(Guid ReceptionId, string Summary)>(PageSize);
            Guid reception = default;
            try
            {
                await foreach (
                    var row in db
                        .ReceptionPathAssessments.AsNoTracking()
                        .Where(a => ids.Contains(a.ReceptionId))
                        .Select(a => new { a.ReceptionId, a.Result })
                        .AsAsyncEnumerable()
                        .WithCancellation(cancellationToken)
                )
                {
                    reception = row.ReceptionId;
                    converted.Add((reception, PathAssessmentSnapshot.ConvertToSummary(row.Result)));
                }
            }
            catch (JsonException error)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new JsonException(
                    $"Path assessment for reception {reception} is malformed.",
                    error
                );
            }
            if (converted.Count != ids.Length)
            {
                // Another setup or expiry changed the batch. Roll back and reselect.
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }
            foreach (var row in converted)
            {
                await db
                    .ReceptionPathAssessments.Where(a =>
                        a.ReceptionId == row.ReceptionId && !a.SummaryStored
                    )
                    .ExecuteUpdateAsync(
                        update =>
                            update
                                .SetProperty(a => a.Result, row.Summary)
                                .SetProperty(a => a.SummaryStored, true),
                        cancellationToken
                    );
            }
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
            after = ids[^1];
        }
    }
}
