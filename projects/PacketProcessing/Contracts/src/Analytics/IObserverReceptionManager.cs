using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface IObserverReceptionManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
