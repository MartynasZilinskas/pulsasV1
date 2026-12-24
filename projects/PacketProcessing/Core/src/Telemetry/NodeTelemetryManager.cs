using System.Collections.Immutable;
using System.Data;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Telemetry.INodeTelemetryManager;

namespace Pulsas.PacketProcessing.Core.Telemetry;

public class NodeTelemetryManager(IDbContextFactory<TrackingDbContext> factory)
    : INodeTelemetryManager
{
    public async Task<ImmutableArray<Series>> ReadAsync(
        Selection selection,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var readings = await DevicesAsync(db, selection, cancellationToken);
        var signals = await SignalsAsync(db, selection, cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        return [.. readings, .. signals];
    }

    private static async Task<ImmutableArray<Series>> DevicesAsync(
        TrackingDbContext db,
        Selection selection,
        CancellationToken cancellationToken
    )
    {
        var from = ReceptionPredicates.StoredBoundary(selection.Buckets[0].From);
        var to = ReceptionPredicates.StoredBoundary(selection.Buckets[^1].To);
        var floor = await db
            .TelemetryBoundaries.Where(b => b.NodeId == selection.NodeId)
            .Select(b => (Instant?)b.PrunedBefore)
            .SingleOrDefaultAsync(cancellationToken)
            ?? Instant.MinValue;
        var rows = db
            .DeviceMeasurements.AsNoTracking()
            .Where(m =>
                !m.Removed
                && !db.RestrictedNodes.Any(n => n.Id == m.NodeId || n.Id == m.ReporterNodeId)
            )
            .Where(r => r.NodeId == selection.NodeId && r.SampledAt >= floor && r.SampledAt < to);
        var baselines = await rows.Where(r => r.SampledAt < from)
            .GroupBy(r => new { r.Metric, r.Source })
            .Select(g =>
                g.OrderByDescending(r => r.SampledAt)
                    .ThenByDescending(r => r.ArrivedAt)
                    .ThenByDescending(r => r.Id)
                    .First()
            )
            .ToArrayAsync(cancellationToken);
        var series = new Dictionary<(DeviceMetric, MeasurementSource), TelemetrySeries>();
        var uptimes = new Dictionary<MeasurementSource, decimal>();
        var reboots = new Dictionary<MeasurementSource, Instant>();
        Instant? compactCounter = null;
        if (floor > Instant.MinValue)
        {
            var prefix = db
                .EligibleTelemetryHours.AsNoTracking()
                .Where(h => h.NodeId == selection.NodeId && h.Start < floor && h.LastAt < to);
            var older = await prefix
                .Where(h => h.LastAt < from)
                .GroupBy(h => new { h.Metric, h.Source })
                .Select(g =>
                    g.OrderByDescending(h => h.LastAt)
                        .ThenByDescending(h => h.LastArrival)
                        .ThenByDescending(h => h.LastSampleId)
                        .First()
                )
                .ToArrayAsync(cancellationToken);
            foreach (var hour in older)
            {
                Merge(hour);
            }
            var reset = await prefix
                .Where(h => h.LastAt < from && h.Metric == DeviceMetric.Uptime)
                .MaxAsync(h => h.LastResetAt, cancellationToken);
            if (reset is { } lastReset)
            {
                reboots[MeasurementSource.ObserverStatus] = lastReset;
            }
            await foreach (
                var hour in prefix
                    .Where(h => h.LastAt >= from)
                    .OrderBy(h => h.LastAt)
                    .ThenBy(h => h.LastArrival)
                    .ThenBy(h => h.LastSampleId)
                    .AsAsyncEnumerable()
                    .WithCancellation(cancellationToken)
            )
            {
                Merge(hour);
            }
        }
        foreach (var row in baselines)
        {
            // These are independent last values, not a chronological uptime history.
            Add(row, baseline: true);
        }

        // A sparse counter can span an uptime-only reboot even before the left edge.
        var earliest = baselines
            .Where(r => r.Metric.Definition().Kind == MeasurementKind.Counter)
            .Select(r => r.SampledAt)
            .Append(compactCounter)
            .Min();
        if (
            earliest is { } start
            && baselines.Any(r => r.Metric == DeviceMetric.Uptime && r.SampledAt > start)
        )
        {
            var history = rows.Where(r => r.Metric == DeviceMetric.Uptime && r.SampledAt < from);
            foreach (
                var row in await history
                    .Where(r => r.SampledAt <= start)
                    .GroupBy(r => r.Source)
                    .Select(g => g.OrderByDescending(r => r.SampledAt).First())
                    .ToArrayAsync(cancellationToken)
            )
            {
                uptimes[row.Source] = row.Value;
            }

            await foreach (
                var row in history
                    .Where(r => r.SampledAt > start)
                    .OrderBy(r => r.SampledAt)
                    .AsAsyncEnumerable()
                    .WithCancellation(cancellationToken)
            )
            {
                TrackBoot(row);
            }
        }
        foreach (var row in baselines.Where(r => r.Metric == DeviceMetric.Uptime))
        {
            uptimes[row.Source] = row.Value;
        }
        await foreach (
            var row in rows.Where(r => r.SampledAt >= from)
                .OrderBy(r => r.SampledAt)
                .ThenByDescending(r => r.Metric == DeviceMetric.Uptime)
                .ThenBy(r => r.ArrivedAt)
                .ThenBy(r => r.Id)
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken)
        )
        {
            Add(row);
        }

        return
        [
            .. series
                .Values.Select(s => s.Build())
                .GroupBy(s => s.Metric)
                .SelectMany(group =>
                    group
                        .OrderByDescending(s => s.Latest.SampledAt.ToNullable())
                        .ThenByDescending(s => s.Source == TelemetrySource.SignedSensorAdvert)
                        .Select((s, index) => s with { Preferred = index == 0 })
                ),
        ];

        void TrackBoot(DeviceMeasurement row)
        {
            if (uptimes.TryGetValue(row.Source, out var last) && row.Value < last)
            {
                reboots[row.Source] = row.SampledAt!.Value;
            }

            uptimes[row.Source] = row.Value;
        }

        void Merge(TelemetryHour hour)
        {
            if (hour.Metric == DeviceMetric.Uptime)
            {
                uptimes[hour.Source] = hour.Last;
                if (hour.LastResetAt is { } reset)
                {
                    reboots[hour.Source] = reset;
                }
            }
            if (
                hour.Metric.Definition().Kind == MeasurementKind.Counter
                && (compactCounter == null || hour.LastAt < compactCounter)
            )
            {
                compactCounter = hour.LastAt;
            }
            GetSeries(hour.Metric, hour.Source).AddHour(hour);
        }

        TelemetrySeries GetSeries(DeviceMetric metric, MeasurementSource input)
        {
            var key = (metric, input);
            if (!series.TryGetValue(key, out var target))
            {
                var (kind, unit) = metric.Definition();
                var source = input switch
                {
                    MeasurementSource.ObserverStatus => TelemetrySource.ObserverStatus,
                    MeasurementSource.SignedSensorAdvert => TelemetrySource.SignedSensorAdvert,
                    _ => throw new InvalidOperationException("Unknown measurement source."),
                };
                target = new(
                    JsonNamingPolicy.SnakeCaseUpper.ConvertName(metric.ToString()),
                    source,
                    kind,
                    unit,
                    default,
                    selection.Buckets,
                    metric is DeviceMetric.TransmitAirtime or DeviceMetric.ReceiveAirtime
                );
                series.Add(key, target);
            }
            return target;
        }

        void Add(DeviceMeasurement row, bool baseline = false)
        {
            if (!baseline && row.Metric == DeviceMetric.Uptime)
            {
                TrackBoot(row);
            }
            GetSeries(row.Metric, row.Source)
                .Add(
                    new(
                        (double)row.Value,
                        Option.FromNullable(row.SampledAt),
                        row.ArrivedAt,
                        Option.FromNullable(row.ReporterNodeId)
                    ),
                    reboots.TryGetValue(row.Source, out var reboot) ? reboot : null
                );
        }
    }

    private static async Task<ImmutableArray<Series>> SignalsAsync(
        TrackingDbContext db,
        Selection selection,
        CancellationToken cancellationToken
    )
    {
        var from = ReceptionPredicates.StoredBoundary(selection.Buckets[0].From);
        var to = ReceptionPredicates.StoredBoundary(selection.Buckets[^1].To);
        var direct = ReceptionPredicates
            .DirectAdverts(db, db.EligibleReceptions)
            .Where(x => x.AdvertiserNodeId == selection.NodeId && x.Reception.ArrivedAt < to)
            .Select(x => x.Reception);
        var signals = new Dictionary<(Guid, string), TelemetrySeries>();
        var rssi = direct
            .Where(r => r.Signal.Rssi != null)
            .Select(r => new
            {
                r.Id,
                r.ObserverId,
                r.ArrivedAt,
                Value = (double)r.Signal.Rssi!.Value,
                Metric = "RSSI",
            });
        var snr = direct
            .Where(r =>
                r.Signal.Snr > double.NegativeInfinity && r.Signal.Snr < double.PositiveInfinity
            )
            .Select(r => new
            {
                r.Id,
                r.ObserverId,
                r.ArrivedAt,
                Value = r.Signal.Snr!.Value,
                Metric = "SNR",
            });
        var samples = rssi.Concat(snr);
        var older = await samples
            .Where(r => r.ArrivedAt < from)
            .GroupBy(r => new { r.ObserverId, r.Metric })
            .Select(g => g.OrderByDescending(r => r.ArrivedAt).ThenByDescending(r => r.Id).First())
            .ToArrayAsync(cancellationToken);
        foreach (var row in older)
        {
            Add(row.ObserverId, row.Metric, row.Value, row.ArrivedAt);
        }

        await foreach (
            var row in samples
                .Where(r => r.ArrivedAt >= from)
                .OrderBy(r => r.ArrivedAt)
                .ThenBy(r => r.Id)
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken)
        )
        {
            Add(row.ObserverId, row.Metric, row.Value, row.ArrivedAt);
        }

        return [.. signals.Values.Select(s => s.Build())];

        void Add(Guid observer, string metric, double value, Instant at)
        {
            if (!signals.TryGetValue((observer, metric), out var target))
            {
                target = new(
                    metric,
                    TelemetrySource.DirectAdvert,
                    MeasurementKind.Gauge,
                    metric == "RSSI" ? "dBm" : "dB",
                    Option.Some(observer),
                    selection.Buckets
                );
                signals.Add((observer, metric), target);
            }
            target.Add(new(value, default, at, default));
        }
    }
}
