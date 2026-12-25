using System.Collections.Immutable;
using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

public class TrafficCompactionManager(
    IDbContextFactory<TrackingDbContext> factory,
    HistoryRetention retention,
    HopPrefixPolicy policy
) : ITrafficCompactionManager
{
    private static readonly Duration Width = Duration.FromHours(1);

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

    public async Task<int> ExpireAsync(Run run, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var cutoff = HistoryRetention.Hour(run.Now - retention.Total);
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
        if (
            await rows.AnyAsync(
                r =>
                    r.PacketId != null
                    && !r.AdvertRejectionProcessed
                    && !r.Suppressed
                    && !db.ReceptionPathAssessments.Any(a =>
                        a.ReceptionId == r.Id && a.HopsProjected && a.SummaryStored
                    ),
                cancellationToken
            )
        )
        {
            return Outcome.AwaitingProcessing;
        }
        var network = new TrafficTotals();
        var observers = new Dictionary<Guid, TrafficTotals>();
        var eligible = db.EligibleReceptions.Where(r => r.ArrivedAt >= start && r.ArrivedAt < end);
        var traffic = eligible.Select(r => new
        {
            r.ObserverId,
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
            }
            network.Add(row.PacketId, row.Content, row.Type, row.Route, row.Rssi, row.Snr);
            observer.Add(row.PacketId, row.Content, row.Type, row.Route, row.Rssi, row.Snr);
        }
        if (observers.Count == 0 && !await rows.AnyAsync(cancellationToken))
        {
            return Outcome.NoEvidence;
        }
        var floods = ReceptionPredicates.FloodHistory(eligible);
        await PathEvidenceManager.CountQualityAsync(
            db,
            floods,
            policy.MinimumBytes,
            (id, width) => observers[id].Quality(width),
            null,
            cancellationToken
        );
        var participation =
            from r in floods
            join h in ResolvedHopManager.Active(db, policy) on r.Id equals h.ReceptionId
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
        await db.TrafficHours.Where(h => h.Start == start).ExecuteDeleteAsync(cancellationToken);
        foreach (var (id, observer) in observers)
        {
            network.IncludeQuality(observer);
            db.ObserverTrafficHours.Add(
                new()
                {
                    Start = start,
                    ObserverId = id,
                    Totals = observer.Serialize(),
                }
            );
        }
        db.TrafficHours.Add(
            new()
            {
                Start = start,
                CompletedAt = hour.Now,
                MinimumHopPrefixBytes = policy.MinimumBytes,
                Totals = network.Serialize(),
            }
        );
        db.RelayTrafficHours.AddRange(relays);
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
