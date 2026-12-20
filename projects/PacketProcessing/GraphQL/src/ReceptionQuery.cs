using System.Text.Json;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("Query")]
public partial class ReceptionQuery
{
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first", "last"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketReceptionConnection> GetMeshPacketReceptionsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        int? last,
        [GraphQLType(typeof(CursorType))] string? before,
        [GraphQLType(typeof(IdType))] string? aroundReceptionId,
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search,
        [Service] IReceptionBrowserManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshPacketReceptions";
        var page = HistoryPage(first, after, last, before, aroundReceptionId);
        var (selection, scope) = HistorySelection(filter, search, grouped: false);
        var result = await reads.ReadReceptionsAsync(
            selection,
            page.LookaheadLimit,
            PositionOf(before ?? after, collection, scope, cursors),
            last.HasValue,
            aroundReceptionId is null
                ? null
                : LookupId(aroundReceptionId, "Expected a reception UUID."),
            cancellationToken
        );
        var (edges, pageInfo) = page.Build(
            result.Rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.ArrivedAt))),
            (cursor, row) => new MeshPacketReceptionEdge(cursor, new(row)),
            result.HasOppositePage
        );
        return new(edges, pageInfo);
    }

    private static ForwardPage HistoryPage(
        int? first,
        string? after,
        int? last,
        string? before,
        string? aroundReceptionId
    )
    {
        if (
            (
                aroundReceptionId is not null
                && (first is null || last is not null || before is not null || after is not null)
            )
            || (last is not null && (first is not null || after is not null))
            || (before is not null && last is null)
        )
        {
            throw Error(
                "INVALID_INPUT",
                "Use first with after or aroundReceptionId, or last with before."
            );
        }
        return new(last ?? first, last.HasValue);
    }

    private static (ReceptionFilter Selection, string Scope) HistorySelection(
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search,
        bool grouped
    )
    {
        var normalized = ReceptionBrowserFilter.FromInput(filter);
        var term = search?.Normalize();
        var baseScope = normalized.EncodeScope();
        var scope = Fingerprint(
            !grouped && term is null ? baseScope : $"{baseScope}:{JsonSerializer.Serialize(term)}"
        );
        return (normalized.ToFilter() with { Search = term }, scope);
    }

    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<ObserverConnection> GetObserversAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        ObserverFilterInput? filter,
        [Service] IReceptionBrowserManager reads,
        [Service] ReceptionBrowserCursor cursors,
        [Service] IClock clock,
        CancellationToken cancellationToken
    )
    {
        const string collection = "observers";
        var page = new ForwardPage(first);
        if (filter?.Name?.Length > 200)
        {
            throw Error("INVALID_INPUT", "Observer name filter is too long.");
        }
        var scope = Fingerprint(JsonSerializer.Serialize(filter ?? new(null, null)));
        var now = clock.GetCurrentInstant();
        var rows = await reads.ReadObserversAsync(
            filter?.Name,
            Observer.Cutoff(now),
            filter?.Online,
            page.LookaheadLimit,
            PositionOf(after, collection, scope, cursors),
            cancellationToken
        );
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.ModifiedAt))),
            (cursor, row) => new ObserverEdge(cursor, Observer.From(row, now))
        );
        return new(edges, pageInfo);
    }

    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<RegionConnection> GetRegionsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IReceptionBrowserManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "regions";
        var page = new ForwardPage(first);
        string? afterCode = null;
        if (after is not null)
        {
            var cursor = cursors.Decode(after, collection);
            afterCode = cursor.RegionCode;
            if (afterCode is null)
            {
                afterCode = await reads.ReadRegionCodeAsync(cursor.Id, cancellationToken);
                if (afterCode is null || Fingerprint(afterCode) != cursor.Scope)
                {
                    throw InvalidCursor();
                }
            }
        }

        var rows = await reads.ReadRegionsAsync(page.LookaheadLimit, afterCode, cancellationToken);
        var (edges, pageInfo) = page.Build(
            rows,
            row =>
                cursors.TryEncode(new(collection, "", row.Id, RegionCode: row.Code))
                ?? cursors.Encode(new(collection, Fingerprint(row.Code), row.Id)),
            (cursor, row) => new RegionEdge(cursor, Region.From(row))
        );
        return new(edges, pageInfo);
    }

    [Cost(10)]
    [GraphQLDescription("Looks up a recorded reception by its UUID.")]
    public async Task<IMeshPacketReceptionByIdResult?> GetMeshPacketReceptionByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        [Service] ReceptionByIdDataLoader receptions,
        CancellationToken cancellationToken
    )
    {
        var receptionId = LookupId(id, "Expected a reception UUID.");
        var reception = await receptions.LoadAsync(receptionId, cancellationToken);
        return reception is null ? new MeshPacketReceptionNotFoundError() : reception;
    }

    internal static Guid LookupId(string value, string errorMessage) =>
        Guid.TryParse(value, out var id) ? id : throw Error("INVALID_INPUT", errorMessage);

    internal static Position? PositionOf(
        string? after,
        string collection,
        string scope,
        ReceptionBrowserCursor cursors
    )
    {
        if (after is null)
        {
            return null;
        }
        var cursor = cursors.Decode(after, collection, scope);
        return new(Parse(cursor.Time), cursor.Id);
    }
}
