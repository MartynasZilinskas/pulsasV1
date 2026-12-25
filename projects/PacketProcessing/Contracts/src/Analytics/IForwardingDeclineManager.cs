using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A fresh verified advert only proves that a repeater is powered and transmitting.
// This detector compares the forwarding it is credited with against its own history,
// while separately requiring the region and its usual observers to be active.
public interface IForwardingDeclineManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
