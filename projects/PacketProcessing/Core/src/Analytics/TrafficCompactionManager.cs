using System.Collections.Immutable;
using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

public class TrafficCompactionManager(
    IDbContextFactory<TrackingDbContext> factory,
    HistoryRetention retention,
    HopPrefixPolicy policy
) : ITrafficCompactionManager
{
    private static readonly Duration Width = Duration.FromHours(1);

    // Only the active comparison window needs legacy detail. A marker also
    // distinguishes a known zero from an hour that has not been evaluated.
    public async Task BackfillLoopsAsync(Run run, CancellationToken cancellationToken)
    {
        var end = HistoryRetention.Hour(run.Now);
        var from = Instant.Max(
            end - Duration.FromHours(24),
            PacketHistory.StoredBoundary(run.Now - retention.Detail)
        );
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var pending = TrafficCoverage
            .Complete(db)
            .Where(h =>
                h.Start >= from
                && h.Start < end
                && h.LoopsCompletedAt == null
                && h.MinimumHopPrefixBytes == policy.MinimumBytes
                && !db.TrafficPruningHours.Any(p => p.Start == h.Start)
            );
        var starts = await pending.Select(h => h.Start).ToArrayAsync(cancellationToken);
        foreach (var start in starts)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
            var claimed = await pending
                .Where(h => h.Start == start)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(h => h.LoopsCompletedAt, (Instant?)run.Now),
                    cancellationToken
                );
            if (claimed == 0)
            {
                continue;
            }
            var until = start + Width;
            var floods = ReceptionPredicates.FloodHistory(
                db.EligibleReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < until)
            );
            await RoutingLoopManager.SummarizeAsync(
                db,
                floods,
                start,
                policy.MinimumBytes,
                cancellationToken
            );
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }
    }

    public async Task<ImmutableArray<Instant>> PendingAsync(
        Run run,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var end = HistoryRetention.Hour(run.Now);
        return
        [
            .. await db
                .MeshPacketReceptions.Where(r => !r.TrafficCompacted && r.ArrivedAt < end)
                .Select(r => ArrivalBuckets.Bin(Width, r.ArrivedAt, NodaConstants.UnixEpoch))
                .Distinct()
                .OrderBy(h => h)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<Instant>> PendingQualityAsync(
        Run run,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return
        [
            .. await QualityCandidates(db, run.Now)
                .Select(h => h.Start)
                .OrderBy(start => start)
                .ToArrayAsync(cancellationToken),
        ];
    }

    // Legacy hours predate detail capture. Filling them must not replace their
    // published totals, relays or markers, so this updates observer rows only.
    public async Task<bool> BackfillQualityAsync(Hour hour, CancellationToken cancellationToken)
    {
        var start = hour.Start;
        if (start != HistoryRetention.Hour(start))
        {
            throw new ArgumentException("Expected a UTC hour boundary.", nameof(hour));
        }
        var end = start + Width;
        if (end > hour.Now)
        {
            return false;
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        if (
            !await QualityCandidates(db, hour.Now)
                .AnyAsync(h => h.Start == start, cancellationToken)
        )
        {
            return false;
        }
        var rows = db.MeshPacketReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        if (await AwaitingProcessingAsync(db, rows, cancellationToken))
        {
            return false;
        }
        var missing = await db
            .ObserverTrafficHours.Where(o => o.Start == start && o.QualityDetail == null)
            .ToArrayAsync(cancellationToken);
        var observers = missing.ToDictionary(
            o => o.ObserverId,
            _ => new PathQualityDetail.Builder()
        );
        var ids = observers.Keys.ToArray();
        var floods = ReceptionPredicates.FloodHistory(
            db.EligibleReceptions.Where(r =>
                r.ArrivedAt >= start && r.ArrivedAt < end && ids.Contains(r.ObserverId)
            )
        );
        var options = await floods
            .Select(r => new { r.ObserverId, r.RegionCode })
            .Distinct()
            .ToArrayAsync(cancellationToken);
        foreach (var option in options)
        {
            observers[option.ObserverId].AddRegion(option.RegionCode);
        }
        await CollectQualityAsync(db, floods, observers, cancellationToken);
        foreach (var row in missing)
        {
            row.QualityDetail = observers[row.ObserverId].Serialize(policy.MinimumBytes);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private IQueryable<TrafficHour> QualityCandidates(TrackingDbContext db, Instant now)
    {
        var end = HistoryRetention.Hour(now);
        var cutoff = PacketHistory.StoredBoundary(now - retention.Detail);
        return TrafficCoverage
            .Complete(db)
            .Where(h =>
                h.Start < end
                && h.Start >= cutoff
                && h.MinimumHopPrefixBytes == policy.MinimumBytes
                && !db.TrafficPruningHours.Any(p => p.Start == h.Start)
                && db.ObserverTrafficHours.Any(o => o.Start == h.Start && o.QualityDetail == null)
            );
    }

    public async Task<ImmutableArray<Instant>> PendingLinksAsync(
        Run run,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var end = HistoryRetention.Hour(run.Now);
        var cutoff = PacketHistory.StoredBoundary(run.Now - retention.Detail);
        return
        [
            .. await LinkCandidates(db, end, cutoff)
                .Select(h => h.Start)
                .OrderBy(start => start)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<bool> BackfillLinksAsync(Hour hour, CancellationToken cancellationToken)
    {
        var start = hour.Start;
        if (start != HistoryRetention.Hour(start))
        {
            throw new ArgumentException("Expected a UTC hour boundary.", nameof(hour));
        }
        var end = start + Width;
        if (end > hour.Now)
        {
            return false;
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var cutoff = PacketHistory.StoredBoundary(hour.Now - retention.Detail);
        if (
            !await LinkCandidates(db, end, cutoff)
                .AnyAsync(h => h.Start == start, cancellationToken)
        )
        {
            return false;
        }
        // The completion flag is written after the rows enter the transaction but
        // before commit, so a concurrent first prune's parent-row update conflicts
        // instead of this backfill committing resurrected identifying detail.
        var rows = db.MeshPacketReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        if (await AwaitingProcessingAsync(db, rows, cancellationToken))
        {
            return false;
        }
        var eligible = db.EligibleReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        var links = await PathEvidenceManager.SummarizeLinksAsync(
            db,
            eligible,
            start,
            policy.MinimumBytes,
            cancellationToken
        );
        await db
            .LinkTrafficHours.Where(r => r.Start == start)
            .ExecuteDeleteAsync(cancellationToken);
        db.LinkTrafficHours.AddRange(links);
        await db.SaveChangesAsync(cancellationToken);
        await db
            .TrafficHours.Where(h => h.Start == start)
            .ExecuteUpdateAsync(
                set => set.SetProperty(h => h.LinksCompletedAt, (Instant?)hour.Now),
                cancellationToken
            );
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private IQueryable<TrafficHour> LinkCandidates(
        TrackingDbContext db,
        Instant end,
        Instant cutoff
    ) =>
        TrafficCoverage
            .Complete(db)
            .Where(h =>
                h.Start < end
                && h.Start >= cutoff
                && h.MinimumHopPrefixBytes == policy.MinimumBytes
                && h.LinksCompletedAt == null
                && !db.TrafficPruningHours.Any(p => p.Start == h.Start)
            );

    private static Task<bool> AwaitingProcessingAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> rows,
        CancellationToken cancellationToken
    ) =>
        rows.AnyAsync(
            r =>
                r.PacketId != null
                && !r.AdvertRejectionProcessed
                && !r.Suppressed
                && !db.ReceptionPathAssessments.Any(a => a.ReceptionId == r.Id),
            cancellationToken
        );

    private Task CollectQualityAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> floods,
        Dictionary<Guid, PathQualityDetail.Builder> quality,
        CancellationToken cancellationToken
    ) =>
        PathEvidenceManager.CountQualityAsync(
            db,
            floods,
            policy.MinimumBytes,
            (id, region, width) => quality[id].Quality(region, width),
            (id, region, hop) => quality[id].Ambiguous(region, hop),
            (id, region, prefix) => quality[id].Missing(region, prefix),
            cancellationToken
        );

    public async Task<int> ExpireAsync(Run run, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var cutoff = HistoryRetention.Hour(run.Now - retention.Total);
        // An open gap can outlive its source detail. Only completed occurrences age out.
        await db
            .ObserverReportFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .ObserverReceptionFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .RepeaterActivityFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .ForwardingDeclineFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .LinkDeclineFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .RouteChangeFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .DistantLinkFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .PropagationFindings.Where(f => f.RecoveredAt < cutoff || f.Members.Count < 3)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .NightGapFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .RoutingLoopFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .ResolutionDeclineFindings.Where(f => f.RecoveredAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        return await db
            .TrafficHours.Where(h => h.Start < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<Outcome> CompactAsync(Hour hour, CancellationToken cancellationToken)
    {
        var start = hour.Start;
        if (start != HistoryRetention.Hour(start))
        {
            throw new ArgumentException("Expected a UTC hour boundary.", nameof(hour));
        }
        var end = start + Width;
        if (end > hour.Now)
        {
            return Outcome.Open;
        }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        if (await db.TrafficPruningHours.AnyAsync(h => h.Start == start, cancellationToken))
        {
            return Outcome.AlreadyPruned;
        }
        var rows = db.MeshPacketReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        if (await AwaitingProcessingAsync(db, rows, cancellationToken))
        {
            return Outcome.AwaitingProcessing;
        }
        var network = new TrafficTotals();
        var observers = new Dictionary<Guid, TrafficTotals>();
        var quality = new Dictionary<Guid, PathQualityDetail.Builder>();
        var eligible = db.EligibleReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        var traffic = eligible.Select(r => new
        {
            r.ObserverId,
            r.RegionCode,
            r.PacketId,
            Content = (Guid?)r.Packet!.ContentId,
            Type = (PacketType?)r.Packet!.Type,
            Route = (RouteType?)r.Packet!.RouteType,
            r.Signal.Rssi,
            r.Signal.Snr,
        });
        await foreach (var row in traffic.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (!observers.TryGetValue(row.ObserverId, out var observer))
            {
                observers[row.ObserverId] = observer = new();
                quality[row.ObserverId] = new();
            }
            // Zero-hop floods still contribute to the filter options.
            if (
                row.Type != PacketType.Trace
                && row.Route is RouteType.Flood or RouteType.TransportFlood
            )
            {
                quality[row.ObserverId].AddRegion(row.RegionCode);
            }
            network.Add(row.PacketId, row.Content, row.Type, row.Route, row.Rssi, row.Snr);
            observer.Add(row.PacketId, row.Content, row.Type, row.Route, row.Rssi, row.Snr);
        }
        if (observers.Count == 0 && !await rows.AnyAsync(cancellationToken))
        {
            return Outcome.NoEvidence;
        }
        var floods = ReceptionPredicates.FloodHistory(eligible);
        await CollectQualityAsync(db, floods, quality, cancellationToken);
        var participation =
            from r in floods
            where r.Packet!.PathPrefixWidth >= policy.MinimumBytes
            join h in ResolvedHopManager.Unrestricted(db) on r.Id equals h.ReceptionId
            group new
            {
                r.Id,
                r.ObserverId,
                r.PacketId,
                r.Packet!.ContentId,
                r.Packet.Type,
            } by h.NodeId into g
            select new RelayTrafficHour
            {
                Start = start,
                NodeId = g.Key,
                HopPositions = g.LongCount(),
                Receptions = g.Select(x => x.Id).Distinct().LongCount(),
                WirePackets = g.Select(x => x.PacketId).Distinct().LongCount(),
                Payloads = g.Select(x => x.ContentId).Distinct().LongCount(),
                Observers = g.Select(x => x.ObserverId).Distinct().LongCount(),
                NonAdvertPayloads = g.Where(x => x.Type != PacketType.Advert)
                    .Select(x => x.ContentId)
                    .Distinct()
                    .LongCount(),
                NetworkNonAdvertPayloads = network.NonAdvertPayloads,
            };
        var relays = await participation.ToArrayAsync(cancellationToken);
        var links = await PathEvidenceManager.SummarizeLinksAsync(
            db,
            eligible,
            start,
            policy.MinimumBytes,
            cancellationToken
        );
        await db.TrafficHours.Where(h => h.Start == start).ExecuteDeleteAsync(cancellationToken);
        await RoutingLoopManager.SummarizeAsync(
            db,
            floods,
            start,
            policy.MinimumBytes,
            cancellationToken
        );
        foreach (var (id, observer) in observers)
        {
            var detail = quality[id];
            foreach (var (width, counts) in detail.Totals())
            {
                observer.IncludeQuality(width, counts);
            }
            network.IncludeQuality(observer);
            db.ObserverTrafficHours.Add(
                new()
                {
                    Start = start,
                    ObserverId = id,
                    Totals = observer.Serialize(),
                    QualityDetail = detail.Serialize(policy.MinimumBytes),
                }
            );
        }
        db.TrafficHours.Add(
            new()
            {
                Start = start,
                CompletedAt = hour.Now,
                LinksCompletedAt = hour.Now,
                LoopsCompletedAt = hour.Now,
                MinimumHopPrefixBytes = policy.MinimumBytes,
                Totals = network.Serialize(),
            }
        );
        db.RelayTrafficHours.AddRange(relays);
        db.LinkTrafficHours.AddRange(links);
        // Touch all inputs, including previously compacted rows. A concurrent first prune
        // must conflict even when the previous summary has already expired.
        await rows.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.TrafficCompacted, true),
            cancellationToken
        );
        await db.SaveChangesAsync(cancellationToken);
        if (end <= hour.Now - retention.Total)
        {
            await db
                .TrafficHours.Where(h => h.Start == start)
                .ExecuteDeleteAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return Outcome.Completed;
    }
}
