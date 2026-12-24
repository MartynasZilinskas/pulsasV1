using NodaTime;
using Pulsas.PacketProcessing.Contracts.Telemetry;

namespace Pulsas.Persistence.Telemetry;

public class TelemetryHour
{
    // Independent key: deleting reporters may leave multiple anonymous gauge contributions.
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public Guid? ReporterNodeId { get; init; }
    public required DeviceMetric Metric { get; init; }
    public required MeasurementSource Source { get; init; }
    public required Instant Start { get; init; }
    public int Count { get; set; }
    public decimal? Minimum { get; set; }
    public decimal? Maximum { get; set; }
    public decimal? Sum { get; set; }
    public decimal First { get; init; }
    public Instant FirstAt { get; init; }
    public decimal Last { get; set; }
    public Instant LastAt { get; set; }
    public Instant LastArrival { get; set; }
    public Guid LastSampleId { get; set; }
    public decimal? Increment { get; set; }
    public double? CoveredSeconds { get; set; }
    public int? Changes { get; set; }
    public int? Resets { get; set; }
    public Instant? LastResetAt { get; set; }
}

// Monotonic even when the corresponding summaries expire or retention increases.
public class TelemetryBoundary
{
    public required Guid NodeId { get; init; }
    public required Instant PrunedBefore { get; set; }
}

// After pruning, a corrected signed sample must not pin the original payload.
public class RemovedSensorAdvert
{
    public required Guid NodeId { get; init; }
    public required byte[] PayloadHash { get; init; }
}
