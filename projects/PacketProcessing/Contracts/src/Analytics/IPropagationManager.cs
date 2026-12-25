using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A propagation event is a group of unusual long-distance links observed close
// together in time and around the same area. It is an observation, not a fault or
// a confirmed cause. The detector only reuses the link observations already
// recorded by the distant link detector.
public interface IPropagationManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
