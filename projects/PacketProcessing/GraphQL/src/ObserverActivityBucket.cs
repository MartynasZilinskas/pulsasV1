using NodaTime;

namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("MeshObserverActivityBucket")]
public record ObserverActivityBucket(
    Instant From,
    Instant To,
    long ReceptionCount,
    long WirePacketCount,
    long SharedPayloadCount,
    MeshTrafficSignalSummary Snr,
    MeshTrafficSignalSummary Rssi
);
