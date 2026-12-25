using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface IObserverReportReadManager
{
    record Position(bool Recovered, Instant Time, Guid Id);

    record Page(int Limit, Option<Position> After);

    record RouteFinding(
        Guid Id,
        Guid FromNodeId,
        Guid ToNodeId,
        string? FromName,
        string? ToName,
        Guid? BridgeNodeId,
        string? BridgeName,
        int MinimumHopPrefixBytes,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        Instant BaselineFrom,
        Instant BaselineTo,
        bool CoverageUnknown,
        int BaselineCoveredHours,
        int RecentCoveredHours,
        int PreviousHops,
        int? CurrentHops,
        int PreviousAlternatives,
        int CurrentAlternatives
    );

    Task<ImmutableArray<RouteFinding>> ReadRouteChangesAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record ResolutionFinding(
        Guid Id,
        string RegionCode,
        int PrefixBytes,
        int MinimumHopPrefixBytes,
        int BaselineDays,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        Instant BaselineFrom,
        Instant BaselineTo,
        bool CoverageUnknown,
        IPathEvidenceManager.WidthQuality Current,
        IPathEvidenceManager.WidthQuality Baseline,
        ImmutableArray<string> Prefixes,
        ImmutableArray<string> NewCollisions
    );

    Task<ImmutableArray<ResolutionFinding>> ReadResolutionDeclinesAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record LoopHop(Guid NodeId, string? Name);

    record LoopExample(Instant ObservedAt, ImmutableArray<LoopHop> Hops);

    record LoopFinding(
        Guid Id,
        Guid NodeId,
        string? Name,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        long AffectedReceptions,
        long EligibleReceptions,
        int DistinctPayloads,
        int MinimumHopPrefixBytes,
        bool CoverageUnknown,
        ImmutableArray<LoopExample> Examples
    );

    Task<ImmutableArray<LoopFinding>> ReadRoutingLoopsAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record NightPeriod(
        Instant Sunset,
        Instant Sunrise,
        Instant SilentFrom,
        Instant ReturnedAt,
        int ForwardingHours,
        int AdvertHours,
        int ReportingObservers,
        double? BatteryVoltage,
        double? SupplyVoltage,
        Instant? UptimeResetAt
    );

    record NightFinding(
        Guid Id,
        Guid NodeId,
        string? Name,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        int AffectedNights,
        int CoveredNights,
        int MinimumHopPrefixBytes,
        bool CoverageUnknown,
        bool Solar,
        ImmutableArray<NightPeriod> Periods
    );

    Task<ImmutableArray<NightFinding>> ReadNightGapsAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record PropagationObservation(
        Guid Id,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant FirstObserved,
        Instant LastObserved,
        string FromArea,
        string ToArea,
        bool CoverageChanged,
        bool PositionsChanged,
        ImmutableArray<DistantFinding> Links
    );

    Task<ImmutableArray<PropagationObservation>> ReadPropagationAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record DistantFinding(
        Guid Id,
        Guid FromNodeId,
        Guid ToNodeId,
        string? FromName,
        string? ToName,
        IPathEvidenceManager.Evidence Evidence,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant FirstObserved,
        Instant LastObserved,
        long Receptions,
        int ActiveHours,
        int PriorCoveredHours,
        int MinimumHopPrefixBytes,
        double DistanceKm,
        double ThresholdKm,
        string FromLocationSource,
        string ToLocationSource,
        bool HistoryUnknown
    );

    Task<ImmutableArray<DistantFinding>> ReadDistantLinksAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record LinkFinding(
        Guid Id,
        Guid FromNodeId,
        Guid ToNodeId,
        string? FromName,
        string? ToName,
        IPathEvidenceManager.Evidence Evidence,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        Instant BaselineFrom,
        Instant LastObserved,
        int RecentHours,
        int BaselineHours,
        int RecentCoveredHours,
        int BaselineCoveredHours,
        int MinimumHopPrefixBytes,
        bool CoverageUnknown,
        bool Lost
    );

    Task<ImmutableArray<LinkFinding>> ReadLinksAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record ForwardingFinding(
        Guid Id,
        Guid NodeId,
        string? NodeName,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        Instant LastAdvert,
        long Forwarded,
        long ExpectedForwarded,
        long RegionalTraffic,
        long ExpectedRegionalTraffic,
        int ReportingObservers,
        int UsualObservers,
        int BaselineDays,
        int MinimumHopPrefixBytes,
        bool InsufficientEvidence
    );

    Task<ImmutableArray<ForwardingFinding>> ReadForwardingAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record RepeaterFinding(
        Guid Id,
        Guid NodeId,
        string? NodeName,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant LastAdvert,
        Instant? LastForwarding,
        long LimitSeconds,
        int ReportingObservers,
        int UsualObservers,
        int MinimumHopPrefixBytes,
        bool CoverageUnknown
    );

    Task<ImmutableArray<RepeaterFinding>> ReadRepeatersAsync(
        Page input,
        CancellationToken cancellationToken
    );

    record Finding(
        Guid Id,
        Guid ObserverId,
        string? ObserverName,
        ImmutableArray<string> RegionCodes,
        ObserverReportAssessment Assessment,
        NetworkHealthSeverity Severity,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant? LastStatusArrival,
        Instant? LastPacketArrival,
        long? ExpectedStatusSeconds,
        long? ExpectedPacketSeconds
    );

    Task<ImmutableArray<Finding>> ReadAsync(Page input, CancellationToken cancellationToken);

    record ReceptionFinding(
        Guid Id,
        Guid ObserverId,
        string? ObserverName,
        Instant DetectedAt,
        Instant CheckedAt,
        Instant? RecoveredAt,
        Instant From,
        Instant To,
        Instant BaselineFrom,
        Instant BaselineTo,
        long Receptions,
        long ExpectedReceptions,
        long PeerReceptions,
        int BaselineDays,
        int PeerCount,
        double? NoiseFloor,
        double? MinimumRssi,
        double? MaximumRssi,
        bool InsufficientEvidence
    );

    Task<ImmutableArray<ReceptionFinding>> ReadReceptionsAsync(
        Page input,
        CancellationToken cancellationToken
    );
}
