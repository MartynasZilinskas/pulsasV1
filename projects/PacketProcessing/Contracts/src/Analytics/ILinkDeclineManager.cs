using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A neighbour link is the directed hourly evidence recorded for completed hours. This
// detector compares the last day with the preceding week so a link that disappears
// while both repeaters stay active is separated from a quiet mesh or missing data.
public interface ILinkDeclineManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
