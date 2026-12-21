using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.TrafficGenerator.Simulation;

public record NetworkTraceEntry(
    long TransmissionId,
    string TransmitterId,
    string ReceiverId,
    ImmutableArray<byte> Raw,
    Instant HeardAt,
    int? HearingIndex,
    string? ForwardingDrop,
    double? Snr = null
);
