using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class PropagationFinding
{
    public required Guid Id { get; init; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public List<PropagationMember> Members { get; set; } = [];
}

public class PropagationMember
{
    public Guid PropagationId { get; set; }
    public Guid FindingId { get; set; }
    public DistantLinkFinding Finding { get; set; } = null!;
    public Instant FirstObserved { get; set; }
    public Instant LastObserved { get; set; }
    public int ActiveHours { get; set; }
    public long Receptions { get; set; }
    public string FromArea { get; set; } = null!;
    public string ToArea { get; set; } = null!;
    public double FromLatitude { get; set; }
    public double FromLongitude { get; set; }
    public double ToLatitude { get; set; }
    public double ToLongitude { get; set; }
    public bool CoverageChanged { get; set; }
    public bool PositionsChanged { get; set; }
}
