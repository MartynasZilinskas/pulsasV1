using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class RoutingLoopHour
{
    public Instant Start { get; init; }
    public Guid NodeId { get; init; }
    public long AffectedReceptions { get; set; }
    public Guid[] PayloadIds { get; set; } = [];
    public Guid[] ExampleIds { get; set; } = [];
}
