using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;

namespace Pulsas.Persistence.Analytics;

// Only registered on the read side. Delivery and maintenance need the entire stored history.
public class PacketHistory(IClock clock, HistoryRetention retention)
{
    public Instant Cutoff => StoredBoundary(clock.GetCurrentInstant() - retention.Detail);

    // Both inclusive lower and exclusive upper bounds round up to PostgreSQL microseconds.
    public static Instant StoredBoundary(Instant instant)
    {
        const int ticksPerMicrosecond = 10;
        var ticks = instant.ToUnixTimeTicks();
        var floor = Instant.FromUnixTimeTicks(
            ticks - ((ticks % ticksPerMicrosecond + ticksPerMicrosecond) % ticksPerMicrosecond)
        );
        return floor == instant ? floor : floor + Duration.FromTicks(ticksPerMicrosecond);
    }
}
