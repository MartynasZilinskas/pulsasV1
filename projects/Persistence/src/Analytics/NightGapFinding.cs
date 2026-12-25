using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class NightGapFinding
{
    public required Guid Id { get; init; }
    public required Guid NodeId { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public int AffectedNights { get; set; }
    public int CoveredNights { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public bool CoverageUnknown { get; set; }
    public bool Solar { get; set; }
    public List<NightGapPeriod> Periods { get; set; } = [];
}

public class NightGapPeriod
{
    public Instant Sunset { get; set; }
    public Instant Sunrise { get; set; }
    public Instant SilentFrom { get; set; }
    public Instant ReturnedAt { get; set; }
    public int ForwardingHours { get; set; }
    public int AdvertHours { get; set; }
    public int ReportingObservers { get; set; }
}
