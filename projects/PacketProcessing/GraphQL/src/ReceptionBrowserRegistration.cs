using HotChocolate.Execution.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pulsas.PacketProcessing.Contracts.Chat;

namespace Pulsas.PacketProcessing.GraphQL;

public static class ReceptionBrowserRegistration
{
    // Explicit query unions keep lookup fields nullable so execution errors preserve sibling data.
    public static IRequestExecutorBuilder AddReceptionBrowser(this IRequestExecutorBuilder graph) =>
        graph
            .AddQueryType<ReceptionQuery>()
            .AddReceptionBrowserTypes()
            .AddType<MeshPacket>()
            .AddType<MeshPacketPayload>()
            .AddType<MeshPacketGroup>()
            .AddType<MeshPacketGroupNotFoundError>()
            .AddType<MeshPacketReception>()
            .AddType<MeshChannel>()
            .AddType<MeshChannelMessage>()
            .AddType<MeshChannelNotFoundError>()
            .AddType<MeshChannelMessageNotFoundError>()
            .AddType(new EnumType<ChannelKind>(descriptor => descriptor.Name("MeshChannelKind")))
            .AddType<ObserverActivitySummary>()
            .AddType<ObserverFloodOverlap>()
            .AddType<MeshPacketNotFoundError>()
            .AddType<MeshPacketPayloadNotFoundError>()
            .AddType<MeshPacketReceptionNotFoundError>()
            .AddType<ObserverNotFoundError>()
            .AddType<OverlapObserversNotFoundError>()
            .AddType<PacketDecodeError>()
            .AddType<RequestPayload>()
            .AddType<ResponsePayload>()
            .AddType<TextPayload>()
            .AddType<AckPayload>()
            .AddType<AdvertPayload>()
            .AddType<DecodedAdvertPayload>()
            .AddType<DecodedGroupTextPayload>()
            .AddType<GroupTextPayload>()
            .AddType<GroupDataPayload>()
            .AddType<AnonymousRequestPayload>()
            .AddType<PathPayload>()
            .AddType<TracePayload>()
            .AddType<MultipartPayload>()
            .AddType<ControlPayload>()
            .AddType<ControlDiscoveryRequest>()
            .AddType<ControlDiscoveryResponse>()
            .AddType<Reserved12Payload>()
            .AddType<Reserved13Payload>()
            .AddType<Reserved14Payload>()
            .AddType<RawCustomPayload>();
}
