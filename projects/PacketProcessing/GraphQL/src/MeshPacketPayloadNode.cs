using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketPayloadReadManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionQuery;

namespace Pulsas.PacketProcessing.GraphQL;

[ObjectType<MeshPacketPayload>]
internal static partial class MeshPacketPayloadNode
{
    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription(
        "Wire packets in packet ID order. First defaults to 20 (range 1–100); after is scoped to this payload's packet list."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public static async Task<MeshPacketConnection> GetPacketsAsync(
        [Parent(requires: nameof(MeshPacketPayload.Id))] MeshPacketPayload payload,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        PacketsByPageDataLoader pages,
        ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshPacketsByPayload";
        var scope = payload.Id.ToString("D");
        var size = PageSize(first);
        var rows = await pages.LoadRequiredAsync(
            new PacketPage(
                payload.Id,
                size + 1,
                after is null ? null : cursors.Decode(after, collection, scope).Id
            ),
            cancellationToken
        );
        var edges = rows.Take(size)
            .Select(packet => new MeshPacketEdge(
                cursors.Encode(new(collection, scope, packet.Id)),
                MeshPacket.FromStored(packet)
            ))
            .ToImmutableArray();
        return new(edges, Page(rows.Length, size, edges.Select(edge => edge.Cursor)));
    }

    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription(
        "Receptions across this payload's packets, newest server arrival first. First defaults to 20 (range 1–100); after is scoped to this payload's reception history."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public static Task<MeshPacketReceptionConnection> GetReceptionsAsync(
        [Parent(requires: nameof(MeshPacketPayload.Id))] MeshPacketPayload payload,
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        ReceptionsByPageDataLoader pages,
        ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    ) =>
        PacketReceptionHistory.ReadAsync(
            payload.Id,
            forPacket: false,
            first,
            after,
            pages,
            cursors,
            cancellationToken
        );
}
