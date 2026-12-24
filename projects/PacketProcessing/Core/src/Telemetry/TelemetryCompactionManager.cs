using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Telemetry.ITelemetryCompactionManager;

namespace Pulsas.PacketProcessing.Core.Telemetry;

public class TelemetryCompactionManager(
    IDbContextFactory<TrackingDbContext> factory,
    HistoryRetention retention
) : ITelemetryCompactionManager
{
    public async Task<ImmutableArray<Guid>> PendingAsync(
        Run run,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var end = HistoryRetention.Hour(run.Now);
        var detail = HistoryRetention.Hour(run.Now - retention.Detail);
        var total = HistoryRetention.Hour(run.Now - retention.Total);
        var work = db
            .DeviceMeasurements.Where(m =>
                !m.Compacted && (m.SampledAt < end || m.SampledAt == null)
                || run.Cleanup
                    && m.SampledAt < detail
                    && !db.TelemetryBoundaries.Any(b =>
                        b.NodeId == m.NodeId && m.SampledAt < b.PrunedBefore
                    )
            )
            .Select(m => m.NodeId)
            .Union(db.TelemetryHours.Where(h => h.Start < total).Select(h => h.NodeId));
        return [.. await work.Order().ToArrayAsync(cancellationToken)];
    }

    public async Task<Result> MaintainAsync(Target target, CancellationToken cancellationToken)
    {
        var (node, run) = target;
        var end = HistoryRetention.Hour(run.Now);
        var detail = HistoryRetention.Hour(run.Now - retention.Detail);
        var total = HistoryRetention.Hour(run.Now - retention.Total);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await IdentityGate.AcquireAsync(db, false, cancellationToken);
        await IdentityGate.CoordinateTelemetryAsync(db, node, true, cancellationToken);
        var boundary = await db.TelemetryBoundaries.SingleOrDefaultAsync(
            b => b.NodeId == node,
            cancellationToken
        );
        var floor = boundary?.PrunedBefore ?? Instant.MinValue;
        var rows = db.DeviceMeasurements.Where(m => m.NodeId == node);
        var mutable = rows.Where(m => m.SampledAt >= floor && m.SampledAt < end);
        var hours = db.TelemetryHours.Where(h => h.NodeId == node);
        var dirty = await mutable
            .Where(m => !m.Compacted)
            .MinAsync(m => m.SampledAt, cancellationToken);
        var written = 0;
        if (dirty is { } first)
        {
            // An uptime-only correction can invalidate a sparse counter many hours later.
            var start = HistoryRetention.Hour(first);
            // An older scheduled run can acquire the target after a newer run. Invalidate
            // any later coverage too, even if its hour is still open to this caller.
            await rows.Where(m => m.SampledAt >= end && m.Compacted)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Compacted, false), cancellationToken);
            var suffix = mutable.Where(m => m.SampledAt >= start);
            await hours.Where(h => h.Start >= start).ExecuteDeleteAsync(cancellationToken);
            var summaries = await RebuildAsync(
                hours.Where(h => h.Start < start),
                suffix,
                cancellationToken
            );
            written = summaries.Count;
            db.TelemetryHours.AddRange(summaries);
            await db.SaveChangesAsync(cancellationToken);
            await suffix.ExecuteUpdateAsync(
                s => s.SetProperty(m => m.Compacted, true),
                cancellationToken
            );
        }
        var pruned = 0;
        if (run.Cleanup && detail > floor)
        {
            var candidates = mutable.Where(m => m.SampledAt < detail);
            if (await candidates.AnyAsync(cancellationToken))
            {
                var width = Duration.FromHours(1);
                if (
                    await candidates.AnyAsync(
                        m =>
                            !m.Compacted
                            || !m.Removed
                                && m.SampledAt >= total
                                && !hours.Any(h =>
                                    h.Start
                                        == ArrivalBuckets.Bin(
                                            width,
                                            m.SampledAt!.Value,
                                            NodaConstants.UnixEpoch
                                        )
                                    && h.Source == m.Source
                                    && h.ReporterNodeId == m.ReporterNodeId
                                    && h.Metric == m.Metric
                                ),
                        cancellationToken
                    )
                )
                {
                    throw new InvalidOperationException(
                        "Telemetry coverage is incomplete. Retaining device detail."
                    );
                }
                // A signed payload identifies both metrics. Retain its replay key, not
                // the packet-content FK or the source value. Status markers have no FK.
                var hashes = await (
                    from m in candidates
                    where m.Removed
                    join c in db.PacketContents on m.ContentId equals c.Id
                    select c.PayloadHash
                )
                    .Distinct()
                    .ToArrayAsync(cancellationToken);
                db.RemovedSensorAdverts.AddRange(
                    hashes.Select(hash => new RemovedSensorAdvert
                    {
                        NodeId = node,
                        PayloadHash = hash,
                    })
                );
                pruned = await candidates
                    .Where(m => !m.Removed || m.ContentId != null)
                    .ExecuteDeleteAsync(cancellationToken);
                if (boundary == null)
                {
                    db.TelemetryBoundaries.Add(new() { NodeId = node, PrunedBefore = detail });
                }
                else
                {
                    boundary.PrunedBefore = detail;
                }
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        var expired = await hours.Where(h => h.Start < total).ExecuteDeleteAsync(cancellationToken);
        var pending = await rows.LongCountAsync(
            m => !m.Compacted && (m.SampledAt == null || m.SampledAt < end),
            cancellationToken
        );
        await tx.CommitAsync(cancellationToken);
        return new(written, pruned, expired, pending);
    }

    private static async Task<ICollection<TelemetryHour>> RebuildAsync(
        IQueryable<TelemetryHour> prefix,
        IQueryable<DeviceMeasurement> suffix,
        CancellationToken cancellationToken
    )
    {
        var prior = await prefix
            .AsNoTracking()
            .GroupBy(h => new
            {
                h.Metric,
                h.Source,
                h.ReporterNodeId,
            })
            .Select(g =>
                g.OrderByDescending(h => h.LastAt)
                    .ThenByDescending(h => h.LastArrival)
                    .ThenByDescending(h => h.LastSampleId)
                    .First()
            )
            .ToArrayAsync(cancellationToken);
        var previous = prior.ToDictionary(
            h => (h.Metric, h.Source, h.ReporterNodeId),
            h => (h.LastAt, h.Last)
        );
        var resets = await prefix
            .Where(h => h.LastResetAt != null)
            .GroupBy(h => new { h.Source, h.ReporterNodeId })
            .Select(g => new
            {
                g.Key.Source,
                g.Key.ReporterNodeId,
                At = g.Max(h => h.LastResetAt),
            })
            .ToDictionaryAsync(x => (x.Source, x.ReporterNodeId), x => x.At, cancellationToken);
        var groups =
            new Dictionary<(Instant, DeviceMetric, MeasurementSource, Guid?), TelemetryHour>();
        var ordered = suffix
            .AsNoTracking()
            .Where(m => !m.Removed)
            .OrderBy(m => m.SampledAt)
            .ThenByDescending(m => m.Metric == DeviceMetric.Uptime)
            .ThenBy(m => m.ArrivedAt)
            .ThenBy(m => m.Id);
        await foreach (var m in ordered.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var at = m.SampledAt!.Value;
            var start = HistoryRetention.Hour(at);
            var key = (start, m.Metric, m.Source, m.ReporterNodeId);
            if (!groups.TryGetValue(key, out var hour))
            {
                groups[key] = hour = new()
                {
                    Id = Guid.CreateVersion7(),
                    Start = start,
                    NodeId = m.NodeId,
                    Metric = m.Metric,
                    Source = m.Source,
                    ReporterNodeId = m.ReporterNodeId,
                    First = m.Value,
                    FirstAt = at,
                };
            }
            hour.Count++;
            hour.Last = m.Value;
            hour.LastAt = at;
            hour.LastArrival = m.ArrivedAt;
            hour.LastSampleId = m.Id;
            var kind = m.Metric.Definition().Kind;
            if (kind == MeasurementKind.Gauge)
            {
                hour.Minimum = Math.Min(hour.Minimum ?? m.Value, m.Value);
                hour.Maximum = Math.Max(hour.Maximum ?? m.Value, m.Value);
                hour.Sum = (hour.Sum ?? 0) + m.Value;
                continue;
            }
            var stream = (m.Metric, m.Source, m.ReporterNodeId);
            var reporter = (m.Source, m.ReporterNodeId);
            var comparable = previous.TryGetValue(stream, out var before) && before.LastAt < at;
            previous[stream] = (at, m.Value);
            if (!comparable)
            {
                continue;
            }
            var delta = m.Value - before.Last;
            var seconds = (at - before.LastAt).TotalSeconds;
            if (kind == MeasurementKind.Counter)
            {
                var airtime =
                    m.Metric is DeviceMetric.TransmitAirtime or DeviceMetric.ReceiveAirtime;
                if (
                    TelemetrySeries.ValidIncrement(
                        (double)delta,
                        seconds,
                        airtime,
                        resets.GetValueOrDefault(reporter) > before.LastAt
                    )
                )
                {
                    hour.Increment = (hour.Increment ?? 0) + delta;
                    hour.CoveredSeconds = (hour.CoveredSeconds ?? 0) + seconds;
                }
            }
            else if (kind == MeasurementKind.State)
            {
                hour.Changes = (hour.Changes ?? 0) + (delta != 0 ? 1 : 0);
            }
            else if (m.Metric == DeviceMetric.Uptime)
            {
                hour.Resets = (hour.Resets ?? 0) + (delta < 0 ? 1 : 0);
                if (delta < 0)
                {
                    hour.LastResetAt = resets[reporter] = at;
                }
            }
        }
        return groups.Values;
    }
}
