using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;

namespace Pulsas.Persistence.Analytics;

// One occurrence per observer and check. Times are server observations except the
// expected intervals, which come from the observer's own bounded recent arrivals.
// Open stays true while the occurrence is unresolved and becomes null on recovery,
// so the nullable unique marker permits one open occurrence per observer.
public class ObserverReportFinding
{
    public required Guid Id { get; init; }
    public required Guid ObserverId { get; init; }
    public required string[] RegionCodes { get; set; }
    public required ObserverReportAssessment Assessment { get; set; }
    public required NetworkHealthSeverity Severity { get; set; }
    public Instant DetectedAt { get; set; }
    public Instant CheckedAt { get; set; }
    public Instant? RecoveredAt { get; set; }
    public Instant? LastStatusArrival { get; set; }
    public Instant? LastPacketArrival { get; set; }
    public long? ExpectedStatusSeconds { get; set; }
    public long? ExpectedPacketSeconds { get; set; }
    public bool? Open { get; set; }
}
