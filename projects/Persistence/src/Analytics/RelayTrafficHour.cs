using NodaTime;

namespace Pulsas.Persistence.Analytics;

public class RelayTrafficHour
{
    public Instant Start { get; init; }
    public Guid NodeId { get; init; }
    public long Receptions { get; init; }
    public long WirePackets { get; init; }
    public long Payloads { get; init; }
    public long Observers { get; init; }
    public long HopPositions { get; init; }
    public long NonAdvertPayloads { get; init; }
    public long NetworkNonAdvertPayloads { get; init; }
}
