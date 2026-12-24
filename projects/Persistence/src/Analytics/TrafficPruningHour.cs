using NodaTime;

namespace Pulsas.Persistence.Analytics;

// Outlives the totals. Rebuilding this hour from remaining or newly arrived rows is never exact.
public class TrafficPruningHour
{
    public Instant Start { get; init; }
}
