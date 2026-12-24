using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Telemetry;

public interface INodeTelemetryManager
{
    record Period(Instant From, Instant To);

    record Selection(Guid NodeId, ImmutableArray<Period> Buckets);

    enum TelemetrySource
    {
        ObserverStatus,
        SignedSensorAdvert,
        DirectAdvert,
    }

    record Reading(
        double Value,
        Option<Instant> SampledAt,
        Instant ArrivedAt,
        Option<Guid> ReporterNodeId
    );

    record Statistics(
        int SampleCount,
        Option<double> LastValue,
        Option<double> Minimum,
        Option<double> Maximum,
        Option<double> Average,
        Option<double> Change,
        Option<double> CoveredSeconds,
        Option<double> UtilizationPercent,
        Option<int> Resets,
        Option<int> StateChanges
    );

    record Series(
        string Metric,
        TelemetrySource Source,
        MeasurementKind Kind,
        string Unit,
        Option<Guid> ObserverId,
        bool Preferred,
        Reading Latest,
        Statistics Summary,
        ImmutableArray<Statistics> Buckets
    );

    Task<ImmutableArray<Series>> ReadAsync(
        Selection selection,
        CancellationToken cancellationToken
    );
}
