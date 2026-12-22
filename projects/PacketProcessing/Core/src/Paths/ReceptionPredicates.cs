using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Paths;

internal static class ReceptionPredicates
{
    public static IQueryable<MeshPacketReception> Apply(
        IQueryable<MeshPacketReception> query,
        ImmutableArray<Guid> observerIds,
        ImmutableArray<string> regionCodes,
        ImmutableArray<PacketType> packetTypes,
        Instant? from,
        Instant? to
    )
    {
        if (!observerIds.IsEmpty)
        {
            var ids = observerIds.ToArray();
            query = query.Where(row => ids.Contains(row.ObserverId));
        }
        if (!regionCodes.IsEmpty)
        {
            var regions = regionCodes.ToArray();
            query = query.Where(row => regions.Contains(row.RegionCode));
        }
        if (!packetTypes.IsEmpty)
        {
            var types = packetTypes.ToArray();
            query = query.Where(row => row.Packet != null && types.Contains(row.Packet.Type));
        }
        if (from is { } lower)
        {
            var bound = StoredBoundary(lower);
            query = query.Where(row => row.ArrivedAt >= bound);
        }
        if (to is { } upper)
        {
            var bound = StoredBoundary(upper);
            query = query.Where(row => row.ArrivedAt < bound);
        }
        return query;
    }

    // Round both bounds up to the next representable PostgreSQL instant so that
    // inclusive lower and exclusive upper comparisons retain their membership.
    internal static Instant StoredBoundary(Instant instant)
    {
        const int ticksPerMicrosecond = 10;
        var ticks = instant.ToUnixTimeTicks();
        var floor = Instant.FromUnixTimeTicks(
            ticks - ((ticks % ticksPerMicrosecond + ticksPerMicrosecond) % ticksPerMicrosecond)
        );
        return floor == instant ? floor : floor + Duration.FromTicks(ticksPerMicrosecond);
    }
}
