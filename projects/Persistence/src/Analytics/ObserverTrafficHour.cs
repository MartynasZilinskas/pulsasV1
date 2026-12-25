using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class ObserverTrafficHour
{
    public Instant Start { get; init; }
    public Guid ObserverId { get; init; }
    public required string Totals { get; init; }

    // Exact hop detail by observer and region. Null marks an hour that predates
    // detail capture or has already lost its source evidence to pruning.
    public string? QualityDetail { get; set; }
}
