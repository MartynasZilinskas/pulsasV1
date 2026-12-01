using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Funcky.Monads;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;

namespace Pulsas.MeshCore.Payloads.Control;

public static class ControlCodec
{
    public static bool TryDecode(
        ReadOnlySpan<byte> payload,
        [NotNullWhen(true)] out ControlPayload? control
    )
    {
        control = Decode(payload).Match<ControlPayload?>(left: _ => null, right: value => value);
        return control is not null;
    }

    public static Either<ControlDecodeError, ControlPayload> Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < 1 or > PacketCodec.MaximumPayloadLength)
        {
            return Either<ControlDecodeError, ControlPayload>.Left(new(payload.Length));
        }

        return new ControlPayload((ControlSubtype)payload[0], [.. payload[1..]]);
    }

    internal static ControlDiscovery? DecodeDiscovery(ControlPayload control)
    {
        var body = control.Body.AsSpan();
        return control.WireSubtype switch
        {
            ControlSubtype.DiscoveryRequest when body.Length is 5 or 9 => new DiscoveryRequest(
                BinaryPrimitives.ReadUInt32LittleEndian(body[1..]),
                body[0],
                (control.SubtypeCode & 1) != 0,
                body.Length == 9 ? BinaryPrimitives.ReadUInt32LittleEndian(body[5..]) : null
            ),
            ControlSubtype.DiscoveryResponse when body.Length is 13 or 37 => new DiscoveryResponse(
                BinaryPrimitives.ReadUInt32LittleEndian(body[1..]),
                (NodeRole)(control.SubtypeCode & 0x0F),
                unchecked((sbyte)body[0]) / 4.0,
                control.Body[5..]
            ),
            _ => null,
        };
    }

    public static Either<ControlEncodeError, byte[]> Encode(ControlPayload control)
    {
        if (control.Body.IsDefault)
        {
            return Either<ControlEncodeError, byte[]>.Left(
                new(ControlEncodeErrorKind.UninitializedBody)
            );
        }

        if (control.Body.Length > PacketCodec.MaximumPayloadLength - 1)
        {
            return Either<ControlEncodeError, byte[]>.Left(
                new(ControlEncodeErrorKind.InvalidBodyLength, control.Body.Length)
            );
        }

        return Either<ControlEncodeError, byte[]>.Right([control.SubtypeCode, .. control.Body]);
    }
}
