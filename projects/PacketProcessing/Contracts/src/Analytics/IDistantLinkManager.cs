using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A distant link is an observation, not a fault. The detector records a new
// directed link whose endpoints are unusually far apart for the local mesh and
// which was not present in the preceding known history.
public interface IDistantLinkManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
