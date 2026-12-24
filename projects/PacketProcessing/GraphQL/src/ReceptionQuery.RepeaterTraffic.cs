using System.Collections.Immutable;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IRepeaterTrafficManager;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(12_001)]
    [GraphQLDescription(
        "Observed flood participation in the [from, to) server-arrival window, at most 30 days. Null for an unknown node. Counts are not transmission or delivery estimates."
    )]
    public async Task<MeshRepeaterTraffic?> GetMeshRepeaterTrafficAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string nodeId,
        Instant from,
        Instant to,
        [Service] IRepeaterTrafficManager reads,
        CancellationToken cancellationToken
    )
    {
        var window = TrafficWindowFrom(from, to, null);
        var result = await reads.ReadAsync(
            new(LookupId(nodeId, "Expected a node UUID."), window.From, window.To),
            cancellationToken
        );
        return result.Match<MeshRepeaterTraffic?>(none: () => null, some: row => new(row));
    }
}

public class MeshRepeaterTraffic(Traffic row)
{
    public MeshRepeaterTrafficSlice Network => new(row.Network);

    [ListSize(AssumedSize = 100)]
    public ImmutableArray<MeshRepeaterTrafficSlice> Regions =>
        [.. row.Regions.Select(r => new MeshRepeaterTrafficSlice(r))];

    [ListSize(AssumedSize = 256)]
    public ImmutableArray<MeshRepeaterTrafficSlice> Scopes =>
        [.. row.Scopes.Select(r => new MeshRepeaterTrafficSlice(r))];
}

public class MeshRepeaterTrafficSlice(Slice row)
{
    public string Key => row.Key;
    public Instant? LastForwardedAt => row.LastForwardedAt.ToNullable();
    public long PayloadCount => row.PayloadCount;
    public long WirePacketCount => row.WirePacketCount;
    public long ReceptionCount => row.ReceptionCount;
    public long AdvertPayloadCount => row.AdvertPayloadCount;
    public long AdvertWirePacketCount => row.AdvertWirePacketCount;
    public long AdvertReceptionCount => row.AdvertReceptionCount;
    public long ObserverCount => row.ObserverCount;
    public long FirstHopCount => row.FirstHopCount;
    public long IntermediateHopCount => row.IntermediateHopCount;
    public long LastHopCount => row.LastHopCount;

    [GraphQLDescription("Distinct non-advert flood payloads credited to this node.")]
    public long AttributedPayloadCount => row.AttributedPayloadCount;

    [GraphQLDescription(
        "All distinct non-advert flood payloads, including paths without attribution."
    )]
    public long TotalPayloadCount => row.TotalPayloadCount;

    [GraphQLDescription("Distinct non-advert flood payloads credited to at least one repeater.")]
    public long CoveredPayloadCount => row.CoveredPayloadCount;
}
