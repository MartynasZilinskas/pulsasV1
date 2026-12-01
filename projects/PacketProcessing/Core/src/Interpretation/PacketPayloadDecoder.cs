using System.Buffers.Binary;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Acks;
using Pulsas.MeshCore.Payloads.Control;
using Pulsas.MeshCore.Payloads.Multipart;
using Pulsas.PacketProcessing.Contracts.Processing;

namespace Pulsas.PacketProcessing.Core.Interpretation;

internal static class PacketPayloadDecoder
{
    internal static PacketPayloadFactsDto Decode(PacketType type, ReadOnlySpan<byte> body) =>
        type switch
        {
            PacketType.Request or PacketType.Response or PacketType.Text or PacketType.Path => new(
                DestinationHash: HashByte(body, 0),
                SourceHash: HashByte(body, 1)
            ),
            PacketType.Ack => new(ChecksumHex: AckChecksum(body)),
            PacketType.GroupText or PacketType.GroupData => new(DestinationHash: HashByte(body, 0)),
            PacketType.AnonymousRequest => new(
                DestinationHash: HashByte(body, 0),
                PublicKey: body.Length >= 33 ? Convert.ToHexStringLower(body[1..33]) : null
            ),
            PacketType.Trace => new(
                Trace: new(
                    body.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(body) : null,
                    body.Length >= 9 ? body[8] : null
                )
            ),
            PacketType.Multipart => new(Multipart: ReadMultipart(body)),
            PacketType.Control => new(Control: ReadControl(body)),
            _ => new(),
        };

    private static string? HashByte(ReadOnlySpan<byte> body, int index) =>
        body.Length > index ? Convert.ToHexStringLower(body.Slice(index, 1)) : null;

    private static MultipartPayloadFacts? ReadMultipart(ReadOnlySpan<byte> body) =>
        MultipartCodec.TryDecode(body, out var multipart)
            ? new(
                multipart.Remaining,
                (int)multipart.PayloadType,
                multipart.PayloadType == PacketType.Ack
                    ? AckChecksum(multipart.Body.AsSpan())
                    : null
            )
            : null;

    private static ControlPayloadFacts? ReadControl(ReadOnlySpan<byte> body)
    {
        if (!ControlCodec.TryDecode(body, out var control))
        {
            return null;
        }

        return control.Discovery switch
        {
            DiscoveryRequest request => new(
                control.SubtypeCode,
                control.WireSubtype,
                Request: new(request.Tag, request.RoleFilter, request.PrefixOnly, request.Since)
            ),
            DiscoveryResponse response => new(
                control.SubtypeCode,
                control.WireSubtype,
                Response: new(
                    response.Tag,
                    (int)response.ClaimedRole,
                    response.ReportedSnrDb,
                    Convert.ToHexStringLower(response.Key.AsSpan()),
                    response.IsKeyPrefix
                )
            ),
            _ => new(control.SubtypeCode, control.WireSubtype),
        };
    }

    private static string? AckChecksum(ReadOnlySpan<byte> body) =>
        AckCodec.TryDecode(body, out var ack)
            ? Convert.ToHexStringLower(ack.Checksum.AsSpan())
            : null;
}
