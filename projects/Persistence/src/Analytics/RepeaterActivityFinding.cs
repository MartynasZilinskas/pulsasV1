using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class RepeaterActivityFinding
{
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant LastAdvert { get; set; }
    public Instant? LastForwarding { get; set; }
    public long LimitSeconds { get; set; }
    public int ReportingObservers { get; set; }
    public int UsualObservers { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public bool CoverageUnknown { get; set; }
}
