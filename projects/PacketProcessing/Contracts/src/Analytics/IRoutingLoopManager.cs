using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A strongly identified repeater that appears twice in one resolved flood path
// cannot forward the same transmission to itself. One reception may repeat a node
// more than once, so occurrences are counted per payload and reception, and a
// chain is never joined across a hop that the prefix policy could not resolve.
public interface IRoutingLoopManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
