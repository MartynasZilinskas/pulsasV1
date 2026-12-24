using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class ObserverTrafficHour
{
    public Instant Start { get; init; }
    public Guid ObserverId { get; init; }
    public required string Totals { get; init; }
}
