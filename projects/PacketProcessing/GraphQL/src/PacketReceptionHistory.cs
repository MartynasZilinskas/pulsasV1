using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketPayloadReadManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;
using static Pulsas.PacketProcessing.GraphQL.ReceptionQuery;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class PacketReceptionHistory
{
    internal static async Task<MeshPacketReceptionConnection> ReadAsync(
        Guid parent,
        bool forPacket,
        int? first,
        string? after,
        ReceptionsByPageDataLoader pages,
        ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        var collection = forPacket
            ? "meshPacketReceptionsByPacket"
            : "meshPacketReceptionsByPayload";
        var scope = parent.ToString("D");
        var page = new ForwardPage(first);
        var rows = await pages.LoadRequiredAsync(
            new ReceptionPage(
                parent,
                forPacket,
                page.LookaheadLimit,
                PositionOf(after, collection, scope, cursors)
            ),
            cancellationToken
        );
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.ArrivedAt))),
            (cursor, row) => new MeshPacketReceptionEdge(cursor, new(row))
        );
        return new(edges, pageInfo);
    }
}
