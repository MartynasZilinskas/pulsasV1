using System.Collections.Immutable;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Telemetry.INodeTelemetryManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;
using Period = Pulsas.PacketProcessing.Contracts.Telemetry.INodeTelemetryManager.Period;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(12_001)]
    [GraphQLDescription(
        "Latest retained readings before to and sample-time history in [from, to), up to 30 days. Direct advert signals use server arrival per receiving observer."
    )]
    public async Task<MeshNodeTelemetry?> GetMeshNodeTelemetryAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string nodeId,
        Instant from,
        Instant to,
        [Service] INodeTelemetryManager reads,
        CancellationToken cancellationToken
    )
    {
        if (from >= to || to - from > Duration.FromDays(30))
        {
            throw Error(
                "INVALID_INPUT",
                "The measurement range must be increasing and at most 30 days."
            );
        }

        var interval = TrafficBuckets.SelectInterval(from, to);
        var selection = new Selection(
            LookupId(nodeId, "Expected a node UUID."),
            [.. TrafficBuckets.Enumerate(from, to, interval).Select(b => new Period(b.From, b.To))]
        );
        var series = await reads.ReadAsync(selection, cancellationToken);
        return new(
            from,
            to,
            interval,
            [.. series.Select(s => new MeshTelemetrySeries(s, selection.Buckets))]
        );
    }
}

public record MeshNodeTelemetry(
    Instant From,
    Instant To,
    int IntervalSeconds,
    [property: ListSize(AssumedSize = 40)] ImmutableArray<MeshTelemetrySeries> Series
);

public class MeshTelemetrySeries(Series row, ImmutableArray<Period> periods)
{
    public string Metric => row.Metric;
    public TelemetrySource Source => row.Source;
    public MeasurementKind Kind => row.Kind;
    public string Unit => row.Unit;

    [GraphQLType(typeof(IdType))]
    public Guid? ObserverId => row.ObserverId.ToNullable();

    [GraphQLDescription(
        "Newest sample for the metric, preferring signed evidence on a tie. Signal readings are independent per observer."
    )]
    public bool Preferred => row.Preferred;
    public MeshTelemetryReading Latest => new(row.Latest);
    public MeshTelemetryStatistics Summary => new(row.Summary);

    [ListSize(AssumedSize = TrafficBuckets.MaximumBuckets)]
    public ImmutableArray<MeshTelemetryBucket> Buckets =>
        [.. row.Buckets.Select((b, i) => new MeshTelemetryBucket(periods[i], b))];
}

public class MeshTelemetryReading(Reading reading)
{
    public double Value => reading.Value;
    public Instant? SampledAt => reading.SampledAt.ToNullable();
    public Instant ArrivedAt => reading.ArrivedAt;

    [GraphQLType(typeof(IdType))]
    public Guid? ReporterNodeId => reading.ReporterNodeId.ToNullable();
}

public class MeshTelemetryBucket(Period period, Statistics stats) : MeshTelemetryStatistics(stats)
{
    public Instant From => period.From;
    public Instant To => period.To;
}

[GraphQLDescription(
    "Statistics without applicable samples or comparable endpoints are null. Each valid counter interval belongs to its later sample, including the full elapsed time since its baseline."
)]
public class MeshTelemetryStatistics(Statistics stats)
{
    public int SampleCount => stats.SampleCount;
    public double? LastValue => stats.LastValue.ToNullable();
    public double? Minimum => stats.Minimum.ToNullable();
    public double? Maximum => stats.Maximum.ToNullable();
    public double? Average => stats.Average.ToNullable();
    public double? Change => stats.Change.ToNullable();
    public double? CoveredSeconds => stats.CoveredSeconds.ToNullable();
    public double? UtilizationPercent => stats.UtilizationPercent.ToNullable();
    public int? Resets => stats.Resets.ToNullable();
    public int? StateChanges => stats.StateChanges.ToNullable();
}
