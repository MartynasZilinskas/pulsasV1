using HotChocolate.CostAnalysis.Types;
using HotChocolate.Resolvers;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription(
        "Groups by shared payload and individual standalone receptions, newest first matching server arrival first. Pages default to 20 (1–100)."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first", "last"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketGroupConnection> GetMeshPacketGroupsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        int? last,
        [GraphQLType(typeof(CursorType))] string? before,
        [GraphQLType(typeof(IdType))] string? aroundReceptionId,
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search,
        [Service] IMeshPacketGroupReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshPacketGroups";
        var page = HistoryPage(first, after, last, before, aroundReceptionId);
        var (selection, scope) = HistorySelection(filter, search, grouped: true);
        var cursor = (before ?? after) is { } value
            ? cursors.Decode(value, collection, scope)
            : null;
        var history = await reads.ReadHistoryAsync(
            new(
                selection,
                page.LookaheadLimit,
                cursor == null
                    ? null
                    : new GroupPosition(
                        Parse(cursor.Time),
                        cursor.RowKind ?? throw InvalidCursor(),
                        cursor.Id
                    ),
                last.HasValue,
                aroundReceptionId == null
                    ? null
                    : LookupId(aroundReceptionId, "Expected a reception UUID.")
            ),
            cancellationToken
        );
        var (edges, info) = page.Build(
            history.Rows,
            row =>
                cursors.Encode(
                    new(
                        collection,
                        scope,
                        row.Position.Id,
                        Time: Format(row.Position.Time),
                        RowKind: row.Position.Kind
                    )
                ),
            (key, row) =>
                new MeshPacketGroupEdge(
                    key,
                    row.Position.Kind == 0
                        ? new MeshPacketGroup(row.Position.Id, selection, scope, row)
                        : new MeshPacketReception(row.First)
                ),
            history.HasOppositePage
        );
        return new(edges, info);
    }

    [Cost(MeshPacketPayload.ReadCost)]
    public async Task<IMeshPacketGroupByIdResult?> GetMeshPacketGroupByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search,
        IResolverContext context,
        [Service] GroupByIdDataLoader groups,
        CancellationToken cancellationToken
    )
    {
        var (selection, scope) = HistorySelection(filter, search, grouped: true);
        var group = await groups.LoadAsync(
            new GroupLookup(
                LookupId(id, "Expected a shared payload UUID."),
                selection,
                scope,
                context.IsSelected(HistoryFields)
            ),
            cancellationToken
        );
        return group is null ? new MeshPacketGroupNotFoundError() : group;
    }

    private const int GroupBatchSize = 32;

    [Cost(MeshPacketPayload.ReadCost)]
    [ListSize(AssumedSize = GroupBatchSize)]
    [GraphQLDescription(
        "Returns each matching group once for up to 32 shared payload IDs. Missing or excluded groups are omitted."
    )]
    public async Task<IReadOnlyList<MeshPacketGroup>> GetMeshPacketGroupsByIdsAsync(
        [GraphQLType(typeof(NonNullType<ListType<NonNullType<IdType>>>))] IReadOnlyList<string> ids,
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search,
        [Service] GroupByIdDataLoader groups,
        CancellationToken cancellationToken
    )
    {
        if (ids.Count > GroupBatchSize)
        {
            throw Error("INVALID_INPUT", "At most 32 shared payload IDs are supported.");
        }
        var (selection, scope) = HistorySelection(filter, search, grouped: true);
        var keys = ids.Select(value => LookupId(value, "Expected a shared payload UUID."))
            .Distinct()
            .Select(id => new GroupLookup(id, selection, scope, true))
            .ToArray();
        if (keys.Length == 0)
        {
            return [];
        }
        var results = await groups.LoadAsync(keys, cancellationToken);
        return [.. results.OfType<MeshPacketGroup>()];
    }

    private static readonly HashSet<string> HistoryFields =
    [
        "summary",
        "displayAlias",
        "payloadType",
        "payloadVersion",
        "payload",
        "scopeName",
        "unresolvedScopeCode",
    ];
}

public record GroupLookup(Guid Id, ReceptionFilter Filter, string Scope, bool NeedsHistory);

internal static class MeshPacketGroupLoaders
{
    [DataLoader]
    public static async Task<Dictionary<GroupLookup, MeshPacketGroup>> GetGroupByIdAsync(
        IReadOnlyList<GroupLookup> keys,
        IMeshPacketGroupReadManager reads,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<GroupLookup, MeshPacketGroup>();
        foreach (var batch in keys.GroupBy(k => (k.Scope, k.NeedsHistory)))
        {
            var ids = batch.Select(k => k.Id).Distinct().ToArray();
            if (!batch.Key.NeedsHistory)
            {
                var matching = await reads.ReadMatchingIdsAsync(
                    batch.First().Filter,
                    ids,
                    cancellationToken
                );
                foreach (var key in batch.Where(k => matching.Contains(k.Id)))
                {
                    result[key] = new(key.Id, key.Filter, key.Scope);
                }
                continue;
            }
            var history = await reads.ReadHistoryAsync(
                new(batch.First().Filter, ids.Length, GroupIds: ids),
                cancellationToken
            );
            var rows = history.Rows.ToDictionary(r => r.Position.Id);
            foreach (var key in batch)
            {
                if (rows.TryGetValue(key.Id, out var row))
                {
                    result[key] = new(key.Id, key.Filter, key.Scope, row);
                }
            }
        }
        return result;
    }
}
