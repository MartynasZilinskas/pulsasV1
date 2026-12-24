using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Paths;

internal static class ReceptionPredicates
{
    internal static IQueryable<MeshPacketReception> FloodHistory(
        IQueryable<MeshPacketReception> rows
    ) =>
        rows.Where(r =>
            r.Packet != null
            && r.Packet.Type != PacketType.Trace
            && (
                r.Packet.RouteType == RouteType.Flood
                || r.Packet.RouteType == RouteType.TransportFlood
            )
        );

    internal record DirectHearing
    {
        public required Guid AdvertiserNodeId { get; init; }
        public required MeshPacketReception Reception { get; init; }
    }

    // The observation identifies a packet/observer pair. Require admission per arrival.
    internal static IQueryable<DirectHearing> DirectAdverts(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> receptions
    ) =>
        from r in receptions
        join o in db.NeighbourObservations
            on new { r.PacketId, r.ObserverId } equals new
            {
                PacketId = (Guid?)o.SourcePacketId,
                o.ObserverId,
            }
        join assessment in db.ReceptionPathAssessments on r.Id equals assessment.ReceptionId
        join advertiser in db.MeshNodes on o.AdvertiserNodeId equals advertiser.Id
        where
            o.FirstHopPrefix == null
            && assessment.AdmitsNeighbourEvidence
            && r.Association != PacketAssociation.Unverified
            && advertiser.PublicKey != r.Observer.PublicKey
        select new DirectHearing { AdvertiserNodeId = o.AdvertiserNodeId, Reception = r };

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
