using System.Collections.Immutable;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

internal class ForwardPage(int? first)
{
    private readonly int size = (first ?? 20) is >= 1 and <= 100 and var value
        ? value
        : throw Error("INVALID_INPUT", "Expected first between 1 and 100.");

    internal int LookaheadLimit => size + 1;

    internal (ImmutableArray<TEdge> Edges, PageInfo PageInfo) Build<TRow, TEdge>(
        ImmutableArray<TRow> rows,
        Func<TRow, string> encodeCursor,
        Func<string, TRow, TEdge> createEdge
    )
    {
        var count = Math.Min(rows.Length, size);
        var edges = ImmutableArray.CreateBuilder<TEdge>(count);
        string? startCursor = null;
        string? endCursor = null;
        for (var index = 0; index < count; index++)
        {
            var row = rows[index];
            endCursor = encodeCursor(row);
            startCursor ??= endCursor;
            edges.Add(createEdge(endCursor, row));
        }
        return (edges.MoveToImmutable(), new(rows.Length > size, false, startCursor, endCursor));
    }
}
