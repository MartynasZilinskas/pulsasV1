using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A repeater that disappears during the night and returns in the morning can look
// like a battery problem or a missing feed. This detector compares the last seven
// nights of forwarding and verified adverts, requires several nights with the same
// overnight silence, and keeps the pattern separate from an observer outage, a
// single maintenance window and ordinary infrequent advertising.
public interface INightGapManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
