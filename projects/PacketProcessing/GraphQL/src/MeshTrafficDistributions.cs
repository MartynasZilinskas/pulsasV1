using System.Collections.Immutable;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.MeshCore.Packets;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshTrafficDistributions(Instant from, Instant to, Distributions result)
{
    public Instant From => from;
    public Instant To => to;
    public MeshTrafficHistoryCoverage HistoryCoverage => MeshTrafficHistoryCoverage.Unknown;

    [GraphQLDescription(
        "Stored frame lengths in bytes, one sample per distinct linked wire packet."
    )]
    public MeshTrafficDistribution FrameSizeBytes => Convert(result.FrameSizeBytes);

    [GraphQLDescription(
        "Finite SNR values in dB, one sample per matching reception with a valid reading."
    )]
    public MeshTrafficDistribution Snr => Convert(result.Snr);

    [GraphQLDescription(
        "RSSI values in dBm, one sample per matching reception with a stored reading."
    )]
    public MeshTrafficDistribution Rssi => Convert(result.Rssi);

    [GraphQLDescription(
        "Independent route, public scope status and recorded path distributions. Each counts matching receptions, including those without a linked packet."
    )]
    public MeshTrafficRouting Routing =>
        new(
            result.Routing.GetOrElse(() =>
                throw new InvalidOperationException("Routing was not selected.")
            )
        );

    private static MeshTrafficDistribution Convert(Distribution distribution) =>
        new(
            distribution.SampleCount,
            [
                .. distribution.Buckets.Select(bucket => new MeshTrafficDistributionBucket(
                    bucket.LowerInclusive.ToNullable(),
                    bucket.UpperExclusive.ToNullable(),
                    bucket.Count
                )),
            ]
        );
}

public record MeshTrafficDistribution(
    long SampleCount,
    [property: ListSize(AssumedSize = 12)] ImmutableArray<MeshTrafficDistributionBucket> Buckets
);

public record MeshTrafficDistributionBucket(int? LowerInclusive, int? UpperExclusive, long Count);

public class MeshTrafficRouting(Routing routing)
{
    [ListSize(AssumedSize = 5)]
    [GraphQLDescription("Null route means no linked packet.")]
    public ImmutableArray<MeshTrafficRouteCount> RouteCounts =>
        [
            .. routing.Routes.Select(r => new MeshTrafficRouteCount(
                r.RouteType.ToNullable(),
                r.Count
            )),
        ];

    [ListSize(AssumedSize = 4)]
    public ImmutableArray<ScopeCount> ScopeCounts => routing.Scopes;

    [ListSize(AssumedSize = 355)]
    [GraphQLDescription(
        "Encoded length and width, null for unknown formats. TRACE records progress, direct records a remaining route, neither counts completed hops."
    )]
    public ImmutableArray<MeshTrafficPathCount> PathCounts =>
        [
            .. routing.Paths.Select(p => new MeshTrafficPathCount(
                p.Kind,
                p.Length.ToNullable(),
                p.WidthBytes.ToNullable(),
                p.Count
            )),
        ];
}

public record MeshTrafficRouteCount(RouteType? RouteType, long Count);

public record MeshTrafficPathCount(TrafficPathKind Kind, int? Length, int? WidthBytes, long Count);
