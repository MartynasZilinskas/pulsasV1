using System.Collections.Immutable;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(12_001), ListSize(AssumedSize = 100)]
    [GraphQLDescription(
        "Directed evidence by type in [from, to) server arrivals. Listener identity and signal samples belong only to directly received adverts."
    )]
    public async Task<ImmutableArray<MeshNeighbourLink>> GetMeshNodeNeighboursAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string nodeId,
        Instant from,
        Instant to,
        [Service] IPathEvidenceManager reads,
        CancellationToken cancellationToken
    )
    {
        var window = TrafficWindowFrom(from, to, null);
        var links = await reads.ReadNeighboursAsync(
            new(LookupId(nodeId, "Expected a node UUID."), window.From, window.To),
            cancellationToken
        );
        return [.. links.Select(row => new MeshNeighbourLink(row))];
    }

    [Cost(12_001)]
    [GraphQLDescription(
        "Flood hop occurrences in [from, to) server arrivals, by saved assessment and current width policy. Catalogue collisions describe possibilities, not packet loss."
    )]
    public async Task<MeshPathQuality> GetMeshPathQualityAsync(
        Instant from,
        Instant to,
        string? regionCode,
        [GraphQLType(typeof(IdType))] string? observerId,
        [Service] IPathEvidenceManager reads,
        CancellationToken cancellationToken
    )
    {
        var window = TrafficWindowFrom(
            from,
            to,
            new(
                observerId == null ? null : [observerId],
                regionCode == null ? null : [regionCode],
                null
            )
        );
        return new(await reads.ReadQualityAsync(window, cancellationToken));
    }
}

public class MeshNeighbourLink(Link link)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid FromId => link.FromId;

    [GraphQLType(typeof(IdType))]
    public Guid? ToId => link.ToId.ToNullable();

    [GraphQLType(typeof(IdType))]
    public Guid? ListenerId => link.ListenerId.ToNullable();
    public MeshNeighbourEvidence Evidence => ToEvidence(link.Evidence);

    internal static MeshNeighbourEvidence ToEvidence(IPathEvidenceManager.Evidence evidence) =>
        evidence switch
        {
            IPathEvidenceManager.Evidence.DirectAdvert => MeshNeighbourEvidence.DirectAdvert,
            IPathEvidenceManager.Evidence.AdvertFirstHop => MeshNeighbourEvidence.AdvertFirstHop,
            IPathEvidenceManager.Evidence.ConsecutiveHops => MeshNeighbourEvidence.ConsecutiveHops,
            _ => throw new InvalidOperationException("Unknown link evidence."),
        };

    public Instant FirstAt => link.FirstAt;
    public Instant LastAt => link.LastAt;

    [GraphQLDescription(
        "Distinct UTC hours with evidence for this directed link and evidence type."
    )]
    public long ActiveHours => link.ActiveHours;

    [GraphQLDescription(
        "Distinct UTC days with evidence for this directed link and evidence type."
    )]
    public long ActiveDays => link.ActiveDays;
    public long ReceptionCount => link.ReceptionCount;
    public double? AverageSnr => link.AverageSnr.ToNullable();
    public double? AverageRssi => link.AverageRssi.ToNullable();
    public long SnrCount => link.SnrCount;
    public long RssiCount => link.RssiCount;
    public bool Reciprocal => link.Reciprocal;
}

public enum MeshNeighbourEvidence
{
    DirectAdvert,
    AdvertFirstHop,
    ConsecutiveHops,
}

public class MeshPathQuality(Quality quality)
{
    public int MinimumHopPrefixBytes => quality.MinimumHopPrefixBytes;

    [ListSize(AssumedSize = 4)]
    public ImmutableArray<MeshPathWidthQuality> Widths =>
        [.. quality.Widths.Select(row => new MeshPathWidthQuality(row))];

    [ListSize(AssumedSize = 100)]
    public ImmutableArray<string> Regions => quality.Regions;

    [GraphQLType(typeof(NonNullType<ListType<NonNullType<IdType>>>)), ListSize(AssumedSize = 100)]
    public ImmutableArray<Guid> Observers => quality.Observers;

    [ListSize(AssumedSize = 256)]
    public ImmutableArray<MeshPathCollision> Collisions =>
        [.. quality.Collisions.Select(row => new MeshPathCollision(row))];
}

public class MeshPathWidthQuality(WidthQuality row)
{
    public int Width => row.Width;
    public long Resolved => row.Resolved;
    public long Ambiguous => row.Ambiguous;
    public long Unresolved => row.Unresolved;
    public long Unknown => row.Unknown;
    public long Pending => row.Pending;
    public long Excluded => row.Excluded;
    public long Unsupported => row.Unsupported;
    public long Rejected => row.Rejected;
}

public class MeshPathCollision(Collision row)
{
    public int Width => row.Width;
    public string Prefix => row.Prefix;
    public long Ambiguous => row.Ambiguous;

    [GraphQLType(typeof(NonNullType<ListType<NonNullType<IdType>>>)), ListSize(AssumedSize = 8)]
    public ImmutableArray<Guid> CandidateIds => row.CandidateIds;

    [GraphQLType(typeof(NonNullType<ListType<NonNullType<IdType>>>)), ListSize(AssumedSize = 8)]
    public ImmutableArray<Guid> CatalogueIds => row.CatalogueIds;
}
