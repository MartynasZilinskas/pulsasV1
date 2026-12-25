using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class ForwardingDeclineFinding
{
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public Instant LastAdvert { get; set; }
    public long Forwarded { get; set; }
    public long ExpectedForwarded { get; set; }
    public long RegionalTraffic { get; set; }
    public long ExpectedRegionalTraffic { get; set; }
    public int ReportingObservers { get; set; }
    public int UsualObservers { get; set; }
    public int BaselineDays { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public bool InsufficientEvidence { get; set; }
}
