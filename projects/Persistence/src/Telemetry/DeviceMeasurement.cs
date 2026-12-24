using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;

namespace Pulsas.Persistence.Telemetry;

public class DeviceMeasurement
{
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public Guid? ReporterNodeId { get; init; }
    public Guid? ContentId { get; init; }
    public required MeasurementSource Source { get; init; }
    public required DeviceMetric Metric { get; init; }
    public required decimal Value { get; init; }
    public bool Removed { get; init; }
    public bool Compacted { get; init; }
    public Instant? SampledAt { get; init; }
    public required Instant ArrivedAt { get; init; }
}
