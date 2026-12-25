using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A route is directed connectivity between two repeaters through completed hourly
// links. This detector compares the last day with the preceding week and reports a
// route that disappeared, became longer or lost one of its distinct first-hop
// alternatives. A missing repeater is reported as the bridge that was on the route.
public interface IRouteChangeManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
