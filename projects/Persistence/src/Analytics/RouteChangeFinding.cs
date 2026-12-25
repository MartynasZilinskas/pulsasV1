using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class RouteChangeFinding
{
    public required Guid Id { get; init; }
    public required Guid FromNodeId { get; init; }
    public required Guid ToNodeId { get; init; }
    public Guid? BridgeNodeId { get; set; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public Instant BaselineFrom { get; set; }
    public Instant BaselineTo { get; set; }
    public bool CoverageUnknown { get; set; }
    public int BaselineCoveredHours { get; set; }
    public int RecentCoveredHours { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public int PreviousHops { get; set; }
    public int? CurrentHops { get; set; }
    public int PreviousAlternatives { get; set; }
    public int CurrentAlternatives { get; set; }
}
