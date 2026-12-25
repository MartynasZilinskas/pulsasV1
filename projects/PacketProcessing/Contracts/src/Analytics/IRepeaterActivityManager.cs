using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// A repeater leaves two independent signs of life: the signed metadata time of its
// last accepted advert, and the packets it strongly forwards. A quiet advert feed
// alone is ordinary firmware behaviour, so both are judged separately.
public interface IRepeaterActivityManager
{
    // Judge every repeater as of the same instant. The check is one transaction and
    // coordinates with the other identity-scoped maintenance checks.
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
