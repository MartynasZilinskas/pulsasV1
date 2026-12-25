using System.Collections.Immutable;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using static Pulsas.PacketProcessing.Contracts.Analytics.IObserverReportReadManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [GraphQLDescription(
        "Observed directed route losses, detours and reductions in alternatives, not simulated removals."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<RouteChangeFindingConnection> GetRouteChangeFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "routeChangeFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadRouteChangesAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new RouteChangeFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription("Sustained declines in resolved flood hops by region and prefix width.")]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<ResolutionDeclineFindingConnection> GetResolutionDeclineFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "resolutionDeclineFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadResolutionDeclinesAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new ResolutionDeclineFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Repeated returns to a repeater within contiguous, strongly resolved flood paths."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<RoutingLoopFindingConnection> GetRoutingLoopFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "routingLoopFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadRoutingLoopsAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new RoutingLoopFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Groups of unusual links consistent with a possible propagation event, not a confirmed cause."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<PropagationFindingConnection> GetPropagationFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "propagationFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadPropagationAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new PropagationFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Recurring nighttime gaps with observed returns and device-supplied telemetry where available."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<NightGapFindingConnection> GetNightGapFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "nightGapFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadNightGapsAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new NightGapFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Unusual directed link distances, reported as observations rather than faults."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<DistantLinkFindingConnection> GetDistantLinkFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "distantLinkFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadDistantLinksAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new DistantLinkFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Directed neighbour links with lost or declining activity, measured in completed UTC hours."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<LinkDeclineFindingConnection> GetLinkDeclineFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "linkDeclineFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadLinksAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new LinkDeclineFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Sustained declines in forwarding by advertising repeaters, compared with equivalent completed hours."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<ForwardingDeclineFindingConnection> GetForwardingDeclineFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "forwardingDeclineFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadForwardingAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new ForwardingDeclineFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Repeater inactivity under the recorded prefix policy. Unknown coverage is not evidence of an outage."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<RepeaterActivityFindingConnection> GetRepeaterActivityFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "repeaterActivityFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadRepeatersAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new RepeaterActivityFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    [GraphQLDescription(
        "Observer reception drops across completed hours. Unknown signal readings are null. Insufficient evidence is not a receiver fault."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<ObserverReceptionFindingConnection> GetObserverReceptionFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "observerReceptionFindings";
        var page = new ForwardPage(first);
        var rows = await reads.ReadReceptionsAsync(
            new(page.LookaheadLimit, FindingPosition(after, collection, cursors)),
            cancellationToken
        );
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new ObserverReceptionFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }

    private static Option<Position> FindingPosition(
        string? after,
        string collection,
        ReceptionBrowserCursor cursors
    )
    {
        if (after == null)
        {
            return default;
        }
        var state = cursors.Decode(after, collection);
        return Option.Some(new Position(state.RowKind == 1, Parse(state.Time), state.Id));
    }

    private static string FindingCursor(
        string collection,
        ReceptionBrowserCursor cursors,
        Guid id,
        Instant detected,
        Instant? recovered
    ) =>
        cursors.Encode(
            new(
                collection,
                "",
                id,
                Time: Format(recovered ?? detected),
                RowKind: recovered == null ? 0 : 1
            )
        );

    [GraphQLDescription(
        "Open observer reporting gaps first, followed by the most recent recoveries. Missing times or intervals indicate unavailable evidence."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<ObserverReportFindingConnection> GetObserverReportFindingsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IObserverReportReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "observerReportFindings";
        var page = new ForwardPage(first);
        var position = FindingPosition(after, collection, cursors);
        var rows = await reads.ReadAsync(new(page.LookaheadLimit, position), cancellationToken);
        var (edges, info) = page.Build(
            rows,
            row => FindingCursor(collection, cursors, row.Id, row.DetectedAt, row.RecoveredAt),
            (cursor, row) => new ObserverReportFindingEdge(cursor, new(row)),
            after != null
        );
        return new(edges, info);
    }
}

public record NightGapFindingConnection(
    ImmutableArray<NightGapFindingEdge> Edges,
    PageInfo PageInfo
);

public record NightGapFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    NightGapFinding Node
);

public class NightGapFinding(NightFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid NodeId => finding.NodeId;
    public string? Name => finding.Name;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public int AffectedNights => finding.AffectedNights;
    public int CoveredNights => finding.CoveredNights;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public bool CoverageUnknown => finding.CoverageUnknown;
    public bool Solar => finding.Solar;

    [ListSize(AssumedSize = 7)]
    public ImmutableArray<NightGapPeriod> Periods =>
        [.. finding.Periods.Select(p => new NightGapPeriod(p))];
}

public class NightGapPeriod(NightPeriod period)
{
    public Instant Sunset => period.Sunset;
    public Instant Sunrise => period.Sunrise;
    public Instant SilentFrom => period.SilentFrom;
    public Instant ReturnedAt => period.ReturnedAt;
    public int ForwardingHours => period.ForwardingHours;
    public int AdvertHours => period.AdvertHours;
    public int ReportingObservers => period.ReportingObservers;
    public double? BatteryVoltage => period.BatteryVoltage;
    public double? SupplyVoltage => period.SupplyVoltage;
    public Instant? UptimeResetAt => period.UptimeResetAt;
}

public record RouteChangeFindingConnection(
    ImmutableArray<RouteChangeFindingEdge> Edges,
    PageInfo PageInfo
);

public record RouteChangeFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    RouteChangeFinding Node
);

public class RouteChangeFinding(RouteFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid FromNodeId => finding.FromNodeId;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid ToNodeId => finding.ToNodeId;
    public string? FromName => finding.FromName;
    public string? ToName => finding.ToName;

    [GraphQLType(typeof(IdType))]
    public Guid? BridgeNodeId => finding.BridgeNodeId;
    public string? BridgeName => finding.BridgeName;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public Instant BaselineFrom => finding.BaselineFrom;
    public Instant BaselineTo => finding.BaselineTo;
    public bool CoverageUnknown => finding.CoverageUnknown;
    public int BaselineCoveredHours => finding.BaselineCoveredHours;
    public int RecentCoveredHours => finding.RecentCoveredHours;
    public int PreviousHops => finding.PreviousHops;
    public int? CurrentHops => finding.CurrentHops;
    public int PreviousAlternatives => finding.PreviousAlternatives;
    public int CurrentAlternatives => finding.CurrentAlternatives;
}

public record ResolutionDeclineFindingConnection(
    ImmutableArray<ResolutionDeclineFindingEdge> Edges,
    PageInfo PageInfo
);

public record ResolutionDeclineFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    ResolutionDeclineFinding Node
);

public class ResolutionDeclineFinding(ResolutionFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;
    public string RegionCode => finding.RegionCode;
    public int PrefixBytes => finding.PrefixBytes;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public int BaselineDays => finding.BaselineDays;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public Instant BaselineFrom => finding.BaselineFrom;
    public Instant BaselineTo => finding.BaselineTo;
    public bool CoverageUnknown => finding.CoverageUnknown;
    public MeshPathWidthQuality Current => new(finding.Current);
    public MeshPathWidthQuality Baseline => new(finding.Baseline);

    [ListSize(AssumedSize = 5)]
    public ImmutableArray<string> Prefixes => finding.Prefixes;

    [ListSize(AssumedSize = 5)]
    public ImmutableArray<string> NewCollisions => finding.NewCollisions;
}

public record RoutingLoopFindingConnection(
    ImmutableArray<RoutingLoopFindingEdge> Edges,
    PageInfo PageInfo
);

public record RoutingLoopFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    RoutingLoopFinding Node
);

public class RoutingLoopFinding(LoopFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid NodeId => finding.NodeId;
    public string? Name => finding.Name;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public long AffectedReceptions => finding.AffectedReceptions;
    public long EligibleReceptions => finding.EligibleReceptions;
    public int DistinctPayloads => finding.DistinctPayloads;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public bool CoverageUnknown => finding.CoverageUnknown;

    [ListSize(AssumedSize = 3)]
    public ImmutableArray<RoutingLoopExample> Examples =>
        [.. finding.Examples.Select(x => new RoutingLoopExample(x))];
}

public class RoutingLoopExample(LoopExample example)
{
    public Instant ObservedAt => example.ObservedAt;

    [ListSize(AssumedSize = 8)]
    public ImmutableArray<RoutingLoopHop> Hops =>
        [.. example.Hops.Select(h => new RoutingLoopHop(h))];
}

public class RoutingLoopHop(LoopHop hop)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid NodeId => hop.NodeId;
    public string? Name => hop.Name;
}

public record PropagationFindingConnection(
    ImmutableArray<PropagationFindingEdge> Edges,
    PageInfo PageInfo
);

public record PropagationFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    PropagationFinding Node
);

public class PropagationFinding(PropagationObservation finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant FirstObserved => finding.FirstObserved;
    public Instant LastObserved => finding.LastObserved;
    public string FromArea => finding.FromArea;
    public string ToArea => finding.ToArea;
    public bool CoverageChanged => finding.CoverageChanged;
    public bool PositionsChanged => finding.PositionsChanged;

    [ListSize(AssumedSize = 20)]
    public ImmutableArray<DistantLinkFinding> Links =>
        [.. finding.Links.Select(link => new DistantLinkFinding(link))];
}

public record DistantLinkFindingConnection(
    ImmutableArray<DistantLinkFindingEdge> Edges,
    PageInfo PageInfo
);

public record DistantLinkFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    DistantLinkFinding Node
);

public class DistantLinkFinding(DistantFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid FromNodeId => finding.FromNodeId;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid ToNodeId => finding.ToNodeId;
    public string? FromName => finding.FromName;
    public string? ToName => finding.ToName;
    public MeshNeighbourEvidence Evidence => MeshNeighbourLink.ToEvidence(finding.Evidence);
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant FirstObserved => finding.FirstObserved;
    public Instant LastObserved => finding.LastObserved;
    public long Receptions => finding.Receptions;
    public int ActiveHours => finding.ActiveHours;
    public int PriorCoveredHours => finding.PriorCoveredHours;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public double DistanceKm => finding.DistanceKm;
    public double ThresholdKm => finding.ThresholdKm;
    public string FromLocationSource => finding.FromLocationSource;
    public string ToLocationSource => finding.ToLocationSource;
    public bool HistoryUnknown => finding.HistoryUnknown;
}

public record LinkDeclineFindingConnection(
    ImmutableArray<LinkDeclineFindingEdge> Edges,
    PageInfo PageInfo
);

public record LinkDeclineFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    LinkDeclineFinding Node
);

public class LinkDeclineFinding(LinkFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid FromNodeId => finding.FromNodeId;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid ToNodeId => finding.ToNodeId;
    public string? FromName => finding.FromName;
    public string? ToName => finding.ToName;
    public MeshNeighbourEvidence Evidence => MeshNeighbourLink.ToEvidence(finding.Evidence);
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public Instant BaselineFrom => finding.BaselineFrom;
    public Instant LastObserved => finding.LastObserved;
    public int RecentHours => finding.RecentHours;
    public int BaselineHours => finding.BaselineHours;
    public int RecentCoveredHours => finding.RecentCoveredHours;
    public int BaselineCoveredHours => finding.BaselineCoveredHours;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public bool CoverageUnknown => finding.CoverageUnknown;
    public bool Lost => finding.Lost;
}

public record ForwardingDeclineFindingConnection(
    ImmutableArray<ForwardingDeclineFindingEdge> Edges,
    PageInfo PageInfo
);

public record ForwardingDeclineFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    ForwardingDeclineFinding Node
);

public class ForwardingDeclineFinding(ForwardingFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid NodeId => finding.NodeId;
    public string? NodeName => finding.NodeName;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public Instant LastAdvert => finding.LastAdvert;
    public long Forwarded => finding.Forwarded;
    public long ExpectedForwarded => finding.ExpectedForwarded;
    public long RegionalTraffic => finding.RegionalTraffic;
    public long ExpectedRegionalTraffic => finding.ExpectedRegionalTraffic;
    public int ReportingObservers => finding.ReportingObservers;
    public int UsualObservers => finding.UsualObservers;
    public int BaselineDays => finding.BaselineDays;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public bool InsufficientEvidence => finding.InsufficientEvidence;
}

public record RepeaterActivityFindingConnection(
    ImmutableArray<RepeaterActivityFindingEdge> Edges,
    PageInfo PageInfo
);

public record RepeaterActivityFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    RepeaterActivityFinding Node
);

public class RepeaterActivityFinding(RepeaterFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid NodeId => finding.NodeId;
    public string? NodeName => finding.NodeName;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant LastAdvert => finding.LastAdvert;
    public Instant? LastForwarding => finding.LastForwarding;
    public long LimitSeconds => finding.LimitSeconds;
    public int ReportingObservers => finding.ReportingObservers;
    public int UsualObservers => finding.UsualObservers;
    public int MinimumHopPrefixBytes => finding.MinimumHopPrefixBytes;
    public bool CoverageUnknown => finding.CoverageUnknown;
}

public record ObserverReceptionFindingConnection(
    ImmutableArray<ObserverReceptionFindingEdge> Edges,
    PageInfo PageInfo
);

public record ObserverReceptionFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    ObserverReceptionFinding Node
);

public class ObserverReceptionFinding(ReceptionFinding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid ObserverId => finding.ObserverId;
    public string? ObserverName => finding.ObserverName;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant From => finding.From;
    public Instant To => finding.To;
    public Instant BaselineFrom => finding.BaselineFrom;
    public Instant BaselineTo => finding.BaselineTo;
    public long Receptions => finding.Receptions;
    public long ExpectedReceptions => finding.ExpectedReceptions;
    public long PeerReceptions => finding.PeerReceptions;
    public int BaselineDays => finding.BaselineDays;
    public int PeerCount => finding.PeerCount;
    public double? NoiseFloor => finding.NoiseFloor;
    public double? MinimumRssi => finding.MinimumRssi;
    public double? MaximumRssi => finding.MaximumRssi;
    public bool InsufficientEvidence => finding.InsufficientEvidence;
}

public record ObserverReportFindingConnection(
    ImmutableArray<ObserverReportFindingEdge> Edges,
    PageInfo PageInfo
);

public record ObserverReportFindingEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    ObserverReportFinding Node
);

public class ObserverReportFinding(Finding finding)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => finding.Id;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid ObserverId => finding.ObserverId;
    public string? ObserverName => finding.ObserverName;
    public ImmutableArray<string> RegionCodes => finding.RegionCodes;
    public ObserverReportAssessment Assessment => finding.Assessment;
    public NetworkHealthSeverity Severity => finding.Severity;
    public Instant DetectedAt => finding.DetectedAt;
    public Instant CheckedAt => finding.CheckedAt;
    public Instant? RecoveredAt => finding.RecoveredAt;
    public Instant? LastStatusArrival => finding.LastStatusArrival;
    public Instant? LastPacketArrival => finding.LastPacketArrival;
    public long? ExpectedStatusSeconds => finding.ExpectedStatusSeconds;
    public long? ExpectedPacketSeconds => finding.ExpectedPacketSeconds;
}
