using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Analytics.IPacketRetentionManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

public class PacketRetentionManager(
    IDbContextFactory<TrackingDbContext> factory,
    HistoryRetention retention
) : IPacketRetentionManager
{
    private const int PageSize = 100;
    private static readonly Duration Width = Duration.FromHours(1);

    public async Task<Result> CleanAsync(Run run, CancellationToken cancellationToken)
    {
        var cutoff = PacketHistory.StoredBoundary(run.Now - retention.Detail);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var expired = db.MeshPacketReceptions.Where(r => r.ArrivedAt < cutoff);
        var hours = await expired
            .Where(r => r.TrafficCompacted)
            .Select(r => ArrivalBuckets.Bin(Width, r.ArrivedAt, NodaConstants.UnixEpoch))
            .Distinct()
            .OrderBy(h => h)
            .ToArrayAsync(cancellationToken);
        long removed = 0;
        foreach (var start in hours)
        {
            Cursor? after = null;
            do
            {
                var result = await PrunePageAsync(start, cutoff, run.Now, after, cancellationToken);
                removed += result.Deleted;
                after = result.Next;
            } while (after != null);
        }
        while (await ReleasePageAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        return new(removed, await expired.LongCountAsync(cancellationToken));
    }

    private record Cursor(Instant At, Guid Id);

    private async Task<(int Deleted, Cursor? Next)> PrunePageAsync(
        Instant start,
        Instant cutoff,
        Instant now,
        Cursor? after,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var end = start + Width;
        var hour = db.MeshPacketReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        // After the totals expire the positive per-hearing markers remain. Age alone
        // never authorizes deletion, not even for rows older than total retention.
        if (
            end > now
            || await hour.AnyAsync(
                r =>
                    !r.TrafficCompacted
                    || (
                        r.PacketId != null
                        && !r.AdvertRejectionProcessed
                        && !r.Suppressed
                        && !db.ReceptionPathAssessments.Any(a =>
                            a.ReceptionId == r.Id && a.HopsProjected && a.SummaryStored
                        )
                    ),
                cancellationToken
            )
            || (
                end > now - retention.Total
                && !await db.TrafficHours.AnyAsync(h => h.Start == start, cancellationToken)
            )
        )
        {
            return (0, null);
        }
        if (after != null)
        {
            hour = hour.Where(r =>
                r.ArrivedAt > after.At || (r.ArrivedAt == after.At && r.Id.CompareTo(after.Id) > 0)
            );
        }
        var page = await hour.Where(r => r.ArrivedAt < cutoff)
            .OrderBy(r => r.ArrivedAt)
            .ThenBy(r => r.Id)
            .Take(PageSize)
            .Select(r => new
            {
                r.Id,
                r.PacketId,
                r.ArrivedAt,
            })
            .ToArrayAsync(cancellationToken);
        if (page.Length == 0)
        {
            return (0, null);
        }
        var next = page.Length == PageSize ? new Cursor(page[^1].ArrivedAt, page[^1].Id) : null;
        if (!await db.TrafficPruningHours.AnyAsync(h => h.Start == start, cancellationToken))
        {
            db.TrafficPruningHours.Add(new() { Start = start });
            // Hop detail cannot be rebuilt exactly once source rows start disappearing.
            // Clear it for every observer in the same transaction as the first prune.
            await db
                .ObserverTrafficHours.Where(h => h.Start == start)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(h => h.QualityDetail, (string?)null),
                    cancellationToken
                );
        }
        var ids = page.Select(r => r.Id).ToArray();
        var packets = page.Where(r => r.PacketId.HasValue)
            .Select(r => r.PacketId!.Value)
            .Distinct()
            .ToArray();
        var retiring = await db
            .MeshPackets.Where(p =>
                packets.Contains(p.Id)
                && !db.MeshPacketReceptions.Any(r => r.PacketId == p.Id && !ids.Contains(r.Id))
            )
            .Select(p => p.Id)
            .ToArrayAsync(cancellationToken);
        var deleted = await RetireAsync(db, ids, retiring, cancellationToken);
        if (deleted == null)
        {
            return (0, next);
        }
        await transaction.CommitAsync(cancellationToken);
        return (deleted.Value, next);
    }

    internal static async Task<int?> RetireAsync(
        TrackingDbContext db,
        Guid[] ids,
        Guid[] retiring,
        CancellationToken cancellationToken
    )
    {
        if (!await RetireObservationsAsync(db, ids, retiring, cancellationToken))
        {
            return null;
        }
        await db.SaveChangesAsync(cancellationToken);
        await db
            .ReceptionPathAssessments.Where(a => ids.Contains(a.ReceptionId))
            .ExecuteDeleteAsync(cancellationToken);
        var deleted = await db
            .MeshPacketReceptions.Where(r => ids.Contains(r.Id))
            .ExecuteDeleteAsync(cancellationToken);
        if (retiring.Length > 0)
        {
            await db
                .MeshPackets.Where(p => retiring.Contains(p.Id))
                .ExecuteUpdateAsync(
                    set => set.SetProperty(p => p.RetentionDeferred, true),
                    cancellationToken
                );
            await RetirePacketsAsync(db, retiring, cancellationToken);
        }
        return deleted;
    }

    private static async Task<bool> RetireObservationsAsync(
        TrackingDbContext db,
        Guid[] ids,
        Guid[] retiring,
        CancellationToken cancellationToken
    )
    {
        var observations = await db
            .NeighbourObservations.Where(o => ids.Contains(o.SourceReceptionId))
            .ToArrayAsync(cancellationToken);
        var retired = new List<Guid>();
        foreach (var observation in observations)
        {
            var next = await db
                .MeshPacketReceptions.Where(r =>
                    r.ObserverId == observation.ObserverId
                    && r.PacketId == observation.SourcePacketId
                    && !ids.Contains(r.Id)
                    && !r.FirstHopInvalidated
                    && r.Association != PacketAssociation.Unverified
                    && db.ReceptionPathAssessments.Any(a =>
                        a.ReceptionId == r.Id && a.AdmitsNeighbourEvidence
                    )
                )
                .OrderByDescending(r => r.ArrivedAt)
                .ThenBy(r => r.Id)
                .Select(r => new { r.Id, r.HeardAt })
                .FirstOrDefaultAsync(cancellationToken);
            if (next is null)
            {
                retired.Add(observation.Id);
                db.NeighbourObservations.Remove(observation);
            }
            else
            {
                observation.SourceReceptionId = next.Id;
                observation.FirstHeardAt = observation.LastHeardAt = next.HeardAt;
            }
        }
        // Legacy support can cross packet boundaries. Defer the page rather than
        // severing a retained candidate's independent source or anchor.
        var affected = db.CandidateNeighbourSupports.Where(s =>
            retired.Contains(s.NeighbourObservationId)
            || (s.TargetReceptionId.HasValue && ids.Contains(s.TargetReceptionId.Value))
            || db.PathHops.Any(h => h.Id == s.AnchorSegmentId && retiring.Contains(h.PacketId))
        );
        if (
            await affected.AnyAsync(
                s =>
                    db.PathHopCandidates.Any(c =>
                        c.Id == s.CandidateId
                        && db.PathHops.Any(h =>
                            h.Id == c.PathHopId && !retiring.Contains(h.PacketId)
                        )
                    ),
                cancellationToken
            )
        )
        {
            return false;
        }
        await affected.ExecuteDeleteAsync(cancellationToken);
        return true;
    }

    // Work only on previously authorized candidates, including a former latest advert
    // released after the last hearing was removed, not arbitrary pre-existing orphans.
    private async Task<bool> ReleasePageAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var packets = await ReleasablePackets(db)
            .OrderBy(p => p.Id)
            .Take(PageSize)
            .Select(p => p.Id)
            .ToArrayAsync(cancellationToken);
        await RetirePacketsAsync(db, packets, cancellationToken);
        var content = await ReleasableContent(db)
            .OrderBy(c => c.Id)
            .Take(PageSize)
            .Select(c => c.Id)
            .ToArrayAsync(cancellationToken);
        if (content.Length > 0)
        {
            await db
                .PacketContents.Where(c => content.Contains(c.Id))
                .ExecuteDeleteAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return packets.Length == PageSize || content.Length == PageSize;
    }

    private static IQueryable<MeshPacket> ReleasablePackets(TrackingDbContext db) =>
        db.MeshPackets.Where(p =>
            p.RetentionDeferred
            && !db.MeshNodes.Any(n => n.LatestAdvertPacketId == p.Id)
            && !db.MeshPacketReceptions.Any(r => r.PacketId == p.Id)
        );

    private static IQueryable<StoredPacketContent> ReleasableContent(TrackingDbContext db) =>
        db.PacketContents.Where(c =>
            c.RetentionDeferred
            && c.ChatMessageId == null
            && !db.MeshPackets.Any(p => p.ContentId == c.Id)
            && !db.DeviceMeasurements.Any(m => m.ContentId == c.Id)
            && !db.PathSteps.Any(s => s.ContentId == c.Id)
        );

    private static async Task RetirePacketsAsync(
        TrackingDbContext db,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return;
        }
        var packets = db.MeshPackets.Where(p => ids.Contains(p.Id));
        var contents = await packets
            .Select(p => p.ContentId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        // Even a protected packet needs only its wire bytes and verified content, not
        // the forwarding trie, candidates, observations or assessment history.
        var hops = db.PathHops.Where(h => ids.Contains(h.PacketId));
        var steps = await hops.Select(h => h.PathStepId).Distinct().ToArrayAsync(cancellationToken);
        await db
            .PathHopCandidates.Where(c => hops.Any(h => h.Id == c.PathHopId))
            .ExecuteDeleteAsync(cancellationToken);
        await hops.ExecuteDeleteAsync(cancellationToken);
        await packets.ExecuteUpdateAsync(
            set => set.SetProperty(p => p.LastPathStepId, (Guid?)null),
            cancellationToken
        );
        await ReleasablePackets(db)
            .Where(p => ids.Contains(p.Id))
            .ExecuteDeleteAsync(cancellationToken);
        var leaves = db.PathSteps.Where(s =>
            steps.Contains(s.Id)
            && !db.PathHops.Any(h => h.PathStepId == s.Id)
            && !db.MeshPackets.Any(p => p.LastPathStepId == s.Id)
            && !db.PathSteps.Any(child => child.ParentStepId == s.Id)
        );
        while (steps.Length > 0)
        {
            await db
                .PathStepCandidates.Where(c => leaves.Any(s => s.Id == c.PathStepId))
                .ExecuteDeleteAsync(cancellationToken);
            if (await leaves.ExecuteDeleteAsync(cancellationToken) == 0)
            {
                break;
            }
        }
        await db
            .PacketContents.Where(c =>
                contents.Contains(c.Id)
                && !db.MeshPackets.Any(p => p.ContentId == c.Id)
                && c.ChatMessageId == null
            )
            .ExecuteUpdateAsync(
                set => set.SetProperty(c => c.RetentionDeferred, true),
                cancellationToken
            );
        await ReleasableContent(db)
            .Where(c => contents.Contains(c.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }
}
