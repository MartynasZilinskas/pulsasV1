using HotChocolate.CostAnalysis.Types;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription(
        "Shared encoded payloads with retained receptions, newest first arrival first. First defaults to 20 (range 1–100); after is scoped to this feed."
    )]
    [ListSize(
        AssumedSize = 100,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = 20,
        SizedFields = ["edges"],
        RequireOneSlicingArgument = false
    )]
    public async Task<MeshPacketPayloadConnection> GetMeshPacketPayloadsAsync(
        int? first,
        [GraphQLType(typeof(CursorType))] string? after,
        [Service] IMeshPacketPayloadReadManager reads,
        [Service] ReceptionBrowserCursor cursors,
        CancellationToken cancellationToken
    )
    {
        const string collection = "meshPacketPayloads";
        const string scope = "";
        var page = new ForwardPage(first);
        var rows = await reads.ReadPayloadsAsync(
            page.LookaheadLimit,
            PositionOf(after, collection, scope, cursors),
            cancellationToken
        );
        var (edges, pageInfo) = page.Build(
            rows,
            row => cursors.Encode(new(collection, scope, row.Id, Time: Format(row.FirstArrivedAt))),
            (cursor, row) => new MeshPacketPayloadEdge(cursor, new(row))
        );
        return new(edges, pageInfo);
    }

    [Cost(MeshPacketPayload.ReadCost)]
    public async Task<IMeshPacketPayloadByIdResult?> GetMeshPacketPayloadByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        [Service] PayloadByIdDataLoader payloads,
        CancellationToken cancellationToken
    )
    {
        var payloadId = LookupId(id, "Expected a mesh packet payload UUID.");
        var payload = await payloads.LoadAsync(payloadId, cancellationToken);
        return payload is null ? new MeshPacketPayloadNotFoundError() : payload;
    }

    [Cost(MeshPacketPayload.ReadCost)]
    [GraphQLDescription(
        "Looks up an exact wire packet by UUID. Its shared payload must have a retained reception."
    )]
    public async Task<IMeshPacketByIdResult?> GetMeshPacketByIdAsync(
        [GraphQLType(typeof(NonNullType<IdType>))] string id,
        [Service] PacketByIdDataLoader packets,
        CancellationToken cancellationToken
    )
    {
        var packetId = LookupId(id, "Expected a mesh packet UUID.");
        var packet = await packets.LoadAsync(packetId, cancellationToken);
        return packet is null ? new MeshPacketNotFoundError() : packet;
    }
}
