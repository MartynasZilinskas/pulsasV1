using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class LinkDeclineFinding
{
    public required Guid Id { get; init; }
    public required Guid FromNodeId { get; init; }
    public required Guid ToNodeId { get; init; }
    public LinkEvidenceKind Evidence { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public Instant BaselineFrom { get; set; }
    public Instant LastObserved { get; set; }
    public int RecentHours { get; set; }
    public int BaselineHours { get; set; }
    public int RecentCoveredHours { get; set; }
    public int BaselineCoveredHours { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public bool CoverageUnknown { get; set; }
    public bool Lost { get; set; }
}
