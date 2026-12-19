using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Nodes.INodeActivityManager;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshNodeActivity(Activity row)
{
    public string? RegionCode => row.RegionCode;
    public Instant? FirstSeenAt => row.FirstSeenAt;
    public Instant? LastReceivedAt => row.LastReceivedAt;

    [GraphQLDescription(
        "Signed timestamp of the last accepted advert metadata, not a reception time."
    )]
    public Instant? LastAdvertAt => row.LastAdvertAt;

    [ListSize(AssumedSize = 100)]
    [GraphQLDescription(
        "Latest verified advert arrival in each observed region, most recent first."
    )]
    public ImmutableArray<MeshNodeRegionActivity> HeardIn =>
        [.. row.HeardIn.Select(r => new MeshNodeRegionActivity(r.RegionCode, r.LastReceivedAt))];

    [ListSize(AssumedSize = 3)]
    [GraphQLDescription(
        "Up to three peers ranked by total admitted direct and unique first-hop observations."
    )]
    public ImmutableArray<MeshNodeNeighbor> Neighbors =>
        [.. row.Neighbors.Select(n => new MeshNodeNeighbor(n.Id, n.Outgoing, n.Incoming))];
}

public record MeshNodeRegionActivity(string RegionCode, Instant LastReceivedAt);

public record MeshNodeNeighbor(
    [property: GraphQLType(typeof(NonNullType<IdType>))] Guid Id,
    int Outgoing,
    int Incoming
)
{
    public int Observations => Outgoing + Incoming;
}
