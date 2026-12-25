using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class ObserverReceptionFinding
{
    public required Guid Id { get; init; }
    public Guid ObserverId { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public Instant BaselineFrom { get; set; }
    public Instant BaselineTo { get; set; }
    public long Receptions { get; set; }
    public long ExpectedReceptions { get; set; }
    public long PeerReceptions { get; set; }
    public int BaselineDays { get; set; }
    public int PeerCount { get; set; }
    public double? NoiseFloor { get; set; }
    public double? MinimumRssi { get; set; }
    public double? MaximumRssi { get; set; }
    public bool InsufficientEvidence { get; set; }
}
