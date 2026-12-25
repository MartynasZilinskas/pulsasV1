using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class ResolutionDeclineFinding
{
    public required Guid Id { get; init; }
    public required string RegionCode { get; init; }
    public int PrefixBytes { get; init; }
    public int MinimumHopPrefixBytes { get; init; }
    public int BaselineDays { get; set; }
    public decimal FirstBaselineRate { get; set; }
    public decimal SecondBaselineRate { get; set; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant From { get; set; }
    public Instant To { get; set; }
    public Instant BaselineFrom { get; set; }
    public Instant BaselineTo { get; set; }
    public bool CoverageUnknown { get; set; }
    public ResolutionCounts Current { get; set; } = new();
    public ResolutionCounts Baseline { get; set; } = new();
    public string[] Prefixes { get; set; } = [];
    public string[] NewCollisions { get; set; } = [];
}

public class ResolutionCounts
{
    public long Resolved { get; set; }
    public long Ambiguous { get; set; }
    public long Unknown { get; set; }
    public long Unresolved { get; set; }
    public long Pending { get; set; }
    public long Rejected { get; set; }
    public long Unsupported { get; set; }
    public long Excluded { get; set; }
}
