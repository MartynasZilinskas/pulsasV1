using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class RoutingLoopFinding
{
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public long AffectedReceptions { get; set; }
    public long EligibleReceptions { get; set; }
    public int DistinctPayloads { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public bool CoverageUnknown { get; set; }
    public Guid[] ExampleIds { get; set; } = [];
}
