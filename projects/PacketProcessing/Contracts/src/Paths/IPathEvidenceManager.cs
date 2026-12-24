using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IPathEvidenceManager
{
    record Neighbours(Guid NodeId, Instant From, Instant To);

    enum Evidence
    {
        DirectAdvert,
        AdvertFirstHop,
        ConsecutiveHops,
    }

    record Link(
        Guid FromId,
        Option<Guid> ToId,
        Option<Guid> ListenerId,
        Evidence Evidence,
        Instant FirstAt,
        Instant LastAt,
        long PayloadCount,
        long ObserverCount,
        long ReceptionCount,
        Option<double> AverageSnr,
        Option<double> AverageRssi,
        long SnrCount,
        long RssiCount,
        bool Reciprocal
    );

    record WidthQuality(
        int Width,
        long Resolved,
        long Ambiguous,
        long Unresolved,
        long Unknown,
        long Pending,
        long Excluded,
        long Unsupported,
        long Rejected
    );

    record Collision(
        int Width,
        string Prefix,
        long Ambiguous,
        ImmutableArray<Guid> CandidateIds,
        ImmutableArray<Guid> CatalogueIds
    );

    record Quality(
        ImmutableArray<WidthQuality> Widths,
        ImmutableArray<string> Regions,
        ImmutableArray<Guid> Observers,
        ImmutableArray<Collision> Collisions,
        int MinimumHopPrefixBytes
    );

    Task<ImmutableArray<Link>> ReadNeighboursAsync(
        Neighbours selection,
        CancellationToken cancellationToken
    );
    Task<Quality> ReadQualityAsync(TrafficWindow window, CancellationToken cancellationToken);
}
