using System.Collections.Immutable;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

internal class ForwardPage(int? first, bool backward = false)
{
    private readonly int size = (first ?? 20) is >= 1 and <= 100 and var value
        ? value
        : throw Error(
            "INVALID_INPUT",
            $"Expected {(backward ? "last" : "first")} between 1 and 100."
        );

    internal int LookaheadLimit => size + 1;

    internal (ImmutableArray<TEdge> Edges, PageInfo PageInfo) Build<TRow, TEdge>(
        ImmutableArray<TRow> rows,
        Func<TRow, string> encodeCursor,
        Func<string, TRow, TEdge> createEdge,
        bool hasOppositePage = false
    )
    {
        if (rows.IsEmpty)
        {
            return ([], new(false, false, null, null));
        }
        var count = Math.Min(rows.Length, size);
        var edges = ImmutableArray.CreateBuilder<TEdge>(count);
        string? startCursor = null;
        string? endCursor = null;
        for (var index = 0; index < count; index++)
        {
            var row = rows[backward ? count - 1 - index : index];
            endCursor = encodeCursor(row);
            startCursor ??= endCursor;
            edges.Add(createEdge(endCursor, row));
        }
        var hasMore = rows.Length > size;
        return (
            edges.MoveToImmutable(),
            new(
                backward ? hasOppositePage : hasMore,
                backward ? hasMore : hasOppositePage,
                startCursor,
                endCursor
            )
        );
    }
}
