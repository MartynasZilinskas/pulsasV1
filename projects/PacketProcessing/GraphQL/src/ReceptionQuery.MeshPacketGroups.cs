using System.Text.Json;
using HotChocolate.CostAnalysis.Types;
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
        if (
            (
                aroundReceptionId != null
                && (first == null || last != null || before != null || after != null)
            )
            || (last != null && (first != null || after != null))
            || (before != null && last == null)
        )
        {
            throw Error(
                "INVALID_INPUT",
                "Use first with after or aroundReceptionId, or last with before."
            );
        }
        var (selection, scope) = GroupSelection(filter, search);
        var page = new ForwardPage(last ?? first, last.HasValue);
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
                        ? new MeshPacketGroup(row, selection, scope)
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
        [Service] GroupByIdDataLoader groups,
        CancellationToken cancellationToken
    )
    {
        var (selection, scope) = GroupSelection(filter, search);
        var group = await groups.LoadAsync(
            new GroupLookup(LookupId(id, "Expected a shared payload UUID."), selection, scope),
            cancellationToken
        );
        return group is null ? new MeshPacketGroupNotFoundError() : group;
    }

    private static (ReceptionFilter Selection, string Scope) GroupSelection(
        MeshPacketReceptionFilterInput? filter,
        MeshPacketSearchInput? search
    )
    {
        var normalized = ReceptionBrowserFilter.FromInput(filter);
        var term = search?.Normalize();
        return (
            normalized.ToFilter() with
            {
                Search = term,
            },
            Fingerprint($"{normalized.EncodeScope()}:{JsonSerializer.Serialize(term)}")
        );
    }
}

public record GroupLookup(Guid Id, ReceptionFilter Filter, string Scope);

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
        foreach (var batch in keys.GroupBy(k => k.Scope))
        {
            var ids = batch.Select(k => k.Id).Distinct().ToArray();
            var history = await reads.ReadHistoryAsync(
                new(batch.First().Filter, ids.Length, GroupIds: ids),
                cancellationToken
            );
            var rows = history.Rows.ToDictionary(r => r.Position.Id);
            foreach (var key in batch)
            {
                if (rows.TryGetValue(key.Id, out var row))
                {
                    result[key] = new(row, key.Filter, key.Scope);
                }
            }
        }
        return result;
    }
}
