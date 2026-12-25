namespace Pulsas.PacketProcessing.Contracts.Analytics;

// Why an observer's contribution to the mesh can no longer be assessed.
public enum ObserverReportAssessment
{
    // Status reports stopped while the observer still delivered packets.
    StatusMissing,

    // Nothing arrived from the observer, so it may be unavailable.
    FeedMissing,

    // The configured ingestion path failed, so no feed can be judged.
    IngestionFailure,

    // The evidence cannot distinguish these causes.
    CoverageUncertain,
}
