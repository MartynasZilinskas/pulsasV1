using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Persistence.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Telemetry.INodeTelemetryManager;
using Period = Pulsas.PacketProcessing.Contracts.Telemetry.INodeTelemetryManager.Period;

namespace Pulsas.PacketProcessing.Core.Telemetry;

internal class TelemetrySeries(
    string metric,
    TelemetrySource source,
    MeasurementKind kind,
    string unit,
    Option<Guid> observerId,
    ImmutableArray<Period> periods,
    bool airtime = false
)
{
    private readonly Totals summary = new();
    private readonly Totals[] buckets = [.. periods.Select(_ => new Totals())];
    private int index;
    private Reading? previous;

    internal void AddHour(TelemetryHour hour)
    {
        // Even when a chart boundary bisects the group, the last endpoint is still
        // an exact baseline. Do not invent a distribution inside an hour.
        previous = new(
            (double)hour.Last,
            Option.Some(hour.LastAt),
            hour.LastArrival,
            Option.FromNullable(hour.ReporterNodeId)
        );
        if (hour.LastAt < periods[0].From)
        {
            return;
        }
        while (hour.LastAt >= periods[index].To)
        {
            index++;
        }
        if (hour.FirstAt >= periods[0].From)
        {
            summary.Merge(hour);
        }
        if (hour.FirstAt >= periods[index].From)
        {
            buckets[index].Merge(hour);
        }
    }

    internal void Add(Reading reading, Instant? lastReboot = null)
    {
        var prior = previous;
        previous = reading;
        var at = reading.SampledAt.GetOrElse(reading.ArrivedAt);
        if (at < periods[0].From)
        {
            return;
        }

        while (at >= periods[index].To)
        {
            index++;
        }

        var value = reading.Value;
        summary.Observe(value);
        buckets[index].Observe(value);
        if (prior is null || kind == MeasurementKind.Gauge)
        {
            return;
        }

        var before = prior.SampledAt.GetOrElse(prior.ArrivedAt);
        var seconds = (at - before).TotalSeconds;
        if (seconds <= 0)
        {
            return;
        }

        var delta = value - prior.Value;
        if (
            kind == MeasurementKind.Counter
            && !ValidIncrement(delta, seconds, airtime, lastReboot > before)
        )
        {
            return;
        }

        // Never prorate a counter. The later endpoint owns the entire measured interval.
        summary.Compare(seconds, delta);
        buckets[index].Compare(seconds, delta);
    }

    internal static bool ValidIncrement(
        double delta,
        double seconds,
        bool airtime,
        bool rebooted
    ) => seconds > 0 && !rebooted && delta >= 0 && (!airtime || delta <= seconds);

    internal Series Build() =>
        new(
            metric,
            source,
            kind,
            unit,
            observerId,
            true,
            previous ?? throw new InvalidOperationException("Missing telemetry sample."),
            summary.Read(kind, airtime),
            [.. buckets.Select(b => b.Read(kind, airtime))]
        );

    private class Totals
    {
        private int count;
        private double last;
        private double minimum = double.PositiveInfinity;
        private double maximum = double.NegativeInfinity;
        private double sum;
        private double change;
        private double covered;
        private int drops;
        private int changes;

        internal void Observe(double value)
        {
            count++;
            last = value;
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
            sum += value;
        }

        internal void Merge(TelemetryHour hour)
        {
            count += hour.Count;
            last = (double)hour.Last;
            if (hour.Sum is { } total)
            {
                minimum = Math.Min(minimum, (double)hour.Minimum!.Value);
                maximum = Math.Max(maximum, (double)hour.Maximum!.Value);
                sum += (double)total;
            }
            if (hour.Increment is { } increment)
            {
                change += (double)increment;
                covered += hour.CoveredSeconds!.Value;
            }
            if (hour.Changes.HasValue || hour.Resets.HasValue)
            {
                compared = true;
                drops += hour.Resets ?? 0;
                changes += hour.Changes ?? 0;
            }
        }

        private bool compared;

        internal void Compare(double seconds, double delta)
        {
            compared = true;
            covered += seconds;
            change += delta;
            if (delta < 0)
            {
                drops++;
            }

            if (delta != 0)
            {
                changes++;
            }
        }

        internal Statistics Read(MeasurementKind kind, bool airtime)
        {
            var gauge = kind == MeasurementKind.Gauge && count > 0;
            var counter = kind == MeasurementKind.Counter && covered > 0;
            return new(
                count,
                count > 0 ? Option.Some(last) : default,
                gauge ? Option.Some(minimum) : default,
                gauge ? Option.Some(maximum) : default,
                gauge ? Option.Some(sum / count) : default,
                counter ? Option.Some(change) : default,
                counter ? Option.Some(covered) : default,
                counter && airtime ? Option.Some(100 * change / covered) : default,
                kind == MeasurementKind.Duration && compared ? Option.Some(drops) : default,
                kind == MeasurementKind.State && compared ? Option.Some(changes) : default
            );
        }
    }
}
