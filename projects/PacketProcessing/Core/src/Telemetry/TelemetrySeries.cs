using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;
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
            && (delta < 0 || lastReboot > before || (airtime && delta > seconds))
        )
        {
            return;
        }

        // Never prorate a counter. The later endpoint owns the entire measured interval.
        summary.Compare(seconds, delta);
        buckets[index].Compare(seconds, delta);
    }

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
        private double average;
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
            average = average * ((count - 1d) / count) + value / count;
        }

        internal void Compare(double seconds, double delta)
        {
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
                gauge ? Option.Some(average) : default,
                counter ? Option.Some(change) : default,
                counter ? Option.Some(covered) : default,
                counter && airtime ? Option.Some(100 * change / covered) : default,
                kind == MeasurementKind.Duration && covered > 0 ? Option.Some(drops) : default,
                kind == MeasurementKind.State && covered > 0 ? Option.Some(changes) : default
            );
        }
    }
}
