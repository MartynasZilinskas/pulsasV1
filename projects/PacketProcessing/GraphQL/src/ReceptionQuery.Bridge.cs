using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(12_001)]
    [GraphQLDescription(
        "Experimental directed bridge estimate. Null while the first background snapshot is pending. The rolling window is clipped to retained detail."
    )]
    public async Task<MeshBridgeReport?> GetMeshNodeBridgeAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string nodeId,
        MeshBridgePeriod period,
        [Service] IBridgeManager reads,
        CancellationToken cancellationToken
    )
    {
        var window = period switch
        {
            MeshBridgePeriod.Day => IBridgeManager.Window.Day,
            MeshBridgePeriod.Week => IBridgeManager.Window.Week,
            MeshBridgePeriod.Month => IBridgeManager.Window.Month,
            _ => throw new InvalidOperationException(),
        };
        var result = await reads.ReadAsync(
            new(LookupId(nodeId, "Expected a node UUID."), window),
            cancellationToken
        );
        return result.Select(r => new MeshBridgeReport(r)).ToNullable();
    }
}

public enum MeshBridgePeriod
{
    Day,
    Week,
    Month,
}

public class MeshBridgeReport(IBridgeManager.Report report)
{
    public Instant From => report.From;
    public Instant To => report.To;
    public Instant CalculatedAt => report.CalculatedAt;
    public int NodeCount => report.NodeCount;
    public int EdgeCount => report.EdgeCount;

    [GraphQLDescription(
        "Null without eligible repeater evidence. Score is directed shortest-path betweenness divided by (n-1)(n-2), zero for fewer than three nodes. Pair counts exclude the removed repeater."
    )]
    public MeshBridgeImpact? Impact =>
        report
            .Result.Select(r => new MeshBridgeImpact(r.Score, r.LostPairs, r.DetourPairs))
            .ToNullable();
}

public record MeshBridgeImpact(double Score, long LostPairs, long DetourPairs);
