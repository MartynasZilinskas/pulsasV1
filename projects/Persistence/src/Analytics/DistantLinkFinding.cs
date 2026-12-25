using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class DistantLinkFinding
{
    public required Guid Id { get; init; }
    public required Guid FromNodeId { get; init; }
    public required Guid ToNodeId { get; init; }
    public LinkEvidenceKind Evidence { get; init; }
    public bool? Open { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant FirstObserved { get; set; }
    public Instant LastObserved { get; set; }
    public long Receptions { get; set; }
    public int ActiveHours { get; set; }
    public int PriorCoveredHours { get; set; }
    public int MinimumHopPrefixBytes { get; set; }
    public double DistanceKm { get; set; }
    public double? FromLatitude { get; init; }
    public double? FromLongitude { get; init; }
    public double? ToLatitude { get; init; }
    public double? ToLongitude { get; init; }
    public double ThresholdKm { get; set; }
    public required string FromLocationSource { get; set; }
    public required string ToLocationSource { get; set; }
    public bool HistoryUnknown { get; set; }
}
