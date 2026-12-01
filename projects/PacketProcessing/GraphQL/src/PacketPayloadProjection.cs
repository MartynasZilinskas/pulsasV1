using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Processing;
using WireControlSubtype = Pulsas.MeshCore.Payloads.Control.ControlSubtype;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class PacketPayloadProjection
{
    internal static IPacketPayload? Read(PacketRow row) =>
        Project(row) switch
        {
            DecodedAdvertPayload advert => new AdvertPayload(
                advert.Type,
                advert.PublicKey,
                advert.Name,
                advert.Role,
                advert.AdvertisedTimestamp,
                row.SignatureStatus
            ),
            DecodedGroupTextPayload text => new GroupTextPayload(
                text.Type,
                text.ChannelHash,
                row.PublicChatMessageId
            ),
            IPacketPayload payload => payload,
            _ => null,
        };

    internal static IDecodedPayload? ReadShared(PacketRow row) =>
        row.PayloadVersion == MeshCorePacket.SupportedPayloadVersion ? Project(row) : null;

    private static IDecodedPayload? Project(PacketRow row)
    {
        if (row.PayloadFacts is not { } facts)
        {
            return null;
        }

        var type = (int)row.Type;
        return row.Type switch
        {
            PacketType.Request => new RequestPayload(type, facts.DestinationHash, facts.SourceHash),
            PacketType.Response => new ResponsePayload(
                type,
                facts.DestinationHash,
                facts.SourceHash
            ),
            PacketType.Text => new TextPayload(type, facts.DestinationHash, facts.SourceHash),
            PacketType.Ack => new AckPayload(type, facts.ChecksumHex),
            PacketType.Advert => new DecodedAdvertPayload(
                type,
                facts.PublicKey,
                facts.Advert?.Name,
                (LegacyNodeRole?)facts.Advert?.RoleCode,
                facts.Advert is { } advert ? Instant.FromUnixTimeSeconds(advert.Timestamp) : null
            ),
            PacketType.GroupText => new DecodedGroupTextPayload(type, facts.DestinationHash),
            PacketType.GroupData => new GroupDataPayload(type, facts.DestinationHash),
            PacketType.AnonymousRequest => new AnonymousRequestPayload(
                type,
                facts.DestinationHash,
                facts.PublicKey
            ),
            PacketType.Path => new PathPayload(type, facts.DestinationHash, facts.SourceHash),
            PacketType.Trace => new TracePayload(type, facts.Trace?.Tag, facts.Trace?.Flags),
            PacketType.Multipart => new MultipartPayload(
                type,
                facts.Multipart?.Remaining,
                facts.Multipart?.PayloadType,
                facts.Multipart?.ChecksumHex
            ),
            PacketType.Control => Control(type, facts.Control),
            (PacketType)12 => new Reserved12Payload(type),
            (PacketType)13 => new Reserved13Payload(type),
            (PacketType)14 => new Reserved14Payload(type),
            PacketType.RawCustom => new RawCustomPayload(type),
            _ => null,
        };
    }

    private static ControlPayload Control(int type, ControlPayloadFacts? facts)
    {
        if (facts is null)
        {
            return new(type, null, null);
        }

        var subtype = facts.Subtype switch
        {
            WireControlSubtype.DiscoveryRequest => ControlSubtype.DiscoveryRequest,
            WireControlSubtype.DiscoveryResponse => ControlSubtype.DiscoveryResponse,
            _ => ControlSubtype.Unknown,
        };
        IControlDiscovery? discovery = facts switch
        {
            { Request: { } request } => new ControlDiscoveryRequest(
                request.Tag,
                request.RoleFilter,
                request.PrefixOnly,
                request.Since is { } since ? Instant.FromUnixTimeSeconds(since) : null
            ),
            { Response: { } response } => new ControlDiscoveryResponse(
                response.Tag,
                response.ClaimedRoleCode,
                response.ReportedSnrDb,
                response.IsKeyPrefix ? null : response.Key,
                response.IsKeyPrefix ? response.Key : null
            ),
            _ => null,
        };
        return new(type, subtype, facts.SubtypeCode, discovery);
    }
}
