using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.TrafficGenerator.Simulation;

public record ObserverHearing(
    string ObserverId,
    ImmutableArray<byte> ObserverPublicKey,
    ImmutableArray<byte> Raw,
    Instant HeardAt,
    int? Rssi = null,
    double? Snr = null,
    int PublishDelayMilliseconds = 0
);
