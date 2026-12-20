using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshPacketGroupEvidence(
    Guid id,
    ReceptionFilter filter,
    string fingerprint,
    MeshPacketEvidenceScope scope
)
{
    private (ForwardPage Page, EvidencePage Request, string Scope) Slice(
        string collection,
        int? first,
        string? after,
        ReceptionBrowserCursor cursors,
        string? pathKey = null,
        Guid? receptionId = null
    )
    {
        if (pathKey is { Length: 0 or > 200 } || pathKey?.Contains('\0') == true)
        {
            throw Error("INVALID_INPUT", "Invalid path key.");
        }
        var page = new ForwardPage(first);
        var signature = Fingerprint(
            receptionId == null
                ? $"{id}:{fingerprint}:{scope}:{pathKey}"
                : $"{id}:{fingerprint}:{scope}:{pathKey}:reception:{receptionId}"
        );
        var cursor = after == null ? null : cursors.Decode(after, collection, signature);
        var position =
            cursor == null
                ? null
                : new Position(
                    cursor.Time == null ? NodaConstants.UnixEpoch : Parse(cursor.Time),
                    cursor.Id
                );
        return (
            page,
            new(
                id,
                filter,
                scope == MeshPacketEvidenceScope.Full,
                page.LookaheadLimit,
                cursor?.PathKey ?? cursor?.RegionCode,
                position,
                pathKey,
                receptionId
            ),
            signature
        );
    }

    [Cost(5000)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketGroupPathConnection> GetPathsAsync(
        [GraphQLType(typeof(IdType))] string? key,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] GroupPathsDataLoader pages,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "groupPaths";
        if (key != null && after != null)
        {
            throw Error("INVALID_INPUT", "An exact path lookup cannot use after.");
        }
        var (page, request, signature) = Slice(collection, first, after, cursors, key);
        var rows = await pages.LoadRequiredAsync(request, cancellationToken);
        var (edges, info) = page.Build(
            rows,
            r => cursors.Encode(new(collection, signature, id, PathKey: r.Key)),
            (cursor, r) => new MeshPacketGroupPathEdge(cursor, new(r)),
            after != null
        );
        return new(edges, info);
    }

    [Cost(5000)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketGroupReceptionConnection> GetReceptionsAsync(
        [GraphQLType(typeof(IdType))] string? receptionId,
        [GraphQLType(typeof(IdType))] string? pathKey,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] GroupReceptionsDataLoader pages,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "groupReceptions";
        if (receptionId != null && after != null)
        {
            throw Error("INVALID_INPUT", "An exact reception lookup cannot use after.");
        }
        var (page, request, signature) = Slice(
            collection,
            first,
            after,
            cursors,
            pathKey,
            receptionId == null
                ? null
                : ReceptionQuery.LookupId(receptionId, "Expected a reception UUID.")
        );
        var rows = await pages.LoadRequiredAsync(request, cancellationToken);
        var (edges, info) = page.Build(
            rows,
            r =>
                cursors.Encode(
                    new(
                        collection,
                        signature,
                        r.Reception.Id,
                        Time: Format(r.Reception.ArrivedAt),
                        PathKey: r.PathKey
                    )
                ),
            (cursor, r) =>
                new MeshPacketGroupReceptionEdge(
                    cursor,
                    new(r.Reception),
                    r.PathKey,
                    r.MatchesSelection,
                    r.MatchesWire,
                    r.PossibleRepeat,
                    r.ObserverPathReceptionCount
                ),
            after != null
        );
        return new(edges, info);
    }

    [Cost(5000)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketGroupRegionConnection> GetRegionsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] GroupRegionsDataLoader pages,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "groupRegions";
        var (page, request, signature) = Slice(collection, first, after, cursors);
        var rows = await pages.LoadRequiredAsync(request, cancellationToken);
        var (edges, info) = page.Build(
            rows,
            r =>
                cursors.Encode(
                    new(
                        collection,
                        signature,
                        r.Region.Id,
                        Time: Format(r.FirstArrivedAt),
                        RegionCode: r.Region.Code
                    )
                ),
            (cursor, r) =>
                new MeshPacketGroupRegionEdge(
                    cursor,
                    Region.From(r.Region),
                    r.ReceptionCount,
                    r.FirstReceptionId,
                    r.FirstArrivedAt
                ),
            after != null
        );
        return new(edges, info);
    }

    [Cost(5000)]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketGroupObserverConnection> GetObserversAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] GroupObserversDataLoader pages,
        [Service] ReceptionBrowserCursor cursors,
        [Service] IClock clock,
        CancellationToken cancellationToken
    )
    {
        const string collection = "groupObservers";
        var (page, request, signature) = Slice(collection, first, after, cursors);
        var rows = await pages.LoadRequiredAsync(request, cancellationToken);
        var now = clock.GetCurrentInstant();
        var (edges, info) = page.Build(
            rows,
            r => cursors.Encode(new(collection, signature, r.Observer.Id)),
            (cursor, r) =>
                new MeshPacketGroupObserverEdge(
                    cursor,
                    Observer.From(r.Observer, now),
                    r.ReceptionCount,
                    r.PossibleRepeatCount
                ),
            after != null
        );
        return new(edges, info);
    }
}

public record MeshPacketGroupPathConnection(
    ImmutableArray<MeshPacketGroupPathEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketGroupPathEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshPacketGroupPath Node
);

public class MeshPacketGroupPath(PathRow row)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public string Key => row.Key;
    public MeshPacketPathEvidence? Path =>
        row.Path is { } path
            ? new(path.Kind, (PathPrefixWidth)path.Width, path.Prefixes, path.ProgressLength)
            : null;
    public long ReceptionCount => row.ReceptionCount;
    public long PossibleRepeatCount => row.PossibleRepeatCount;
}

public record MeshPacketPathEvidence(
    PathAssessmentKind Kind,
    PathPrefixWidth PrefixWidth,
    [property: ListSize(AssumedSize = PacketCodec.MaximumPathLength)]
        IReadOnlyList<string>? Prefixes,
    int? ProgressLength
);

public record MeshPacketGroupReceptionConnection(
    ImmutableArray<MeshPacketGroupReceptionEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketGroupReceptionEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    MeshPacketReception Node,
    [property: GraphQLType(typeof(NonNullType<IdType>))] string PathKey,
    bool MatchesSelection,
    bool MatchesWire,
    bool PossibleRepeat,
    long? ObserverPathReceptionCount
);

public record MeshPacketGroupRegionConnection(
    ImmutableArray<MeshPacketGroupRegionEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketGroupRegionEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    Region Node,
    long ReceptionCount,
    [property: GraphQLType(typeof(NonNullType<IdType>))] Guid FirstReceptionId,
    Instant FirstArrivedAt
);

public record MeshPacketGroupObserverConnection(
    ImmutableArray<MeshPacketGroupObserverEdge> Edges,
    PageInfo PageInfo
);

public record MeshPacketGroupObserverEdge(
    [property: GraphQLType(typeof(NonNullType<CursorType>))] string Cursor,
    Observer Node,
    long ReceptionCount,
    long PossibleRepeatCount
);
