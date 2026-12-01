using Pulsas.MeshCore.Payloads.Control;
using Xunit;

namespace Pulsas.MeshCore.Tests.Payloads.Control;

public class ControlTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(183)]
    public void Preserves_every_subtype_and_opaque_body(int bodyLength)
    {
        for (var code = 0; code <= byte.MaxValue; code++)
        {
            byte[] bytes = [(byte)code, .. new byte[bodyLength]];
            var control = Assert.IsType<ControlPayload>(
                ControlCodec
                    .Decode(bytes)
                    .Match<object>(left: error => error, right: value => value)
            );
            Assert.Equal((byte)code, control.SubtypeCode);
            Assert.Equal(
                bytes,
                ControlCodec
                    .Encode(control)
                    .Match<object>(left: error => error, right: value => value)
            );
        }
    }

    [Fact]
    public void Body_is_copied_without_claiming_discovery_body_validation()
    {
        byte[] bytes = [8, 0, 0x12, 0, 0x12];
        Assert.True(ControlCodec.TryDecode(bytes, out var control));
        bytes[1] = 99;
        Assert.Equal(
            new byte[] { 8, 0, 0x12, 0, 0x12 },
            ControlCodec.Encode(control).Match<object>(left: error => error, right: value => value)
        );
    }

    [Theory]
    [InlineData("80043412DCEF", false, null)]
    [InlineData("81043412DCEF00F15365", true, 1_700_000_000u)]
    [InlineData("81043412DCEF00000000", true, 0u)]
    public void Decodes_wire_discovery_request(string hex, bool prefixOnly, uint? since)
    {
        Assert.True(ControlCodec.TryDecode(Convert.FromHexString(hex), out var control));
        Assert.Equal(ControlSubtype.DiscoveryRequest, control.WireSubtype);
        var discovery = Assert.NotNull(control.Discovery);
        var request = Assert.IsType<DiscoveryRequest>(discovery.Value);
        Assert.Equal(0x04, request.RoleFilter);
        Assert.Equal(0xEFDC1234u, request.Tag);
        Assert.Equal(request.Tag, discovery.Tag);
        Assert.Equal(prefixOnly, request.PrefixOnly);
        Assert.Equal(since, request.Since);
    }

    [Theory]
    [InlineData("AABBCCDDEEFF1234", true)]
    [InlineData("AABBCCDDEEFF1234000102030405060708090A0B0C0D0E0F1011121314151617", false)]
    public void Decodes_wire_discovery_response(string keyHex, bool isPrefix)
    {
        Assert.True(
            ControlCodec.TryDecode(Convert.FromHexString("92F73412DCEF" + keyHex), out var control)
        );
        Assert.Equal(ControlSubtype.DiscoveryResponse, control.WireSubtype);
        var discovery = Assert.NotNull(control.Discovery);
        var response = Assert.IsType<DiscoveryResponse>(discovery.Value);
        Assert.Equal(2, (byte)response.ClaimedRole);
        Assert.Equal(-2.25, response.ReportedSnrDb);
        Assert.Equal(0xEFDC1234u, response.Tag);
        Assert.Equal(response.Tag, discovery.Tag);
        Assert.Equal(isPrefix, response.IsKeyPrefix);
        Assert.Equal(keyHex, Convert.ToHexString(response.Key.AsSpan()));
    }

    [Theory]
    [InlineData("08043412DCEF", 0)]
    [InlineData("A2AB", 10)]
    [InlineData("80043412DC", 8)]
    [InlineData("81043412DCEF00F153", 8)]
    [InlineData("81043412DCEF00F1536500", 8)]
    [InlineData("92F73412DCEFAABBCCDDEEFF12", 9)]
    [InlineData("92F73412DCEFAABBCCDDEEFF123400", 9)]
    public void Keeps_unknown_subtypes_and_malformed_discovery_opaque(string hex, byte subtype)
    {
        var bytes = Convert.FromHexString(hex);
        Assert.True(ControlCodec.TryDecode(bytes, out var control));
        Assert.Equal((ControlSubtype)subtype, control.WireSubtype);
        Assert.Null(control.Discovery);
        Assert.Equal(
            bytes,
            ControlCodec.Encode(control).Match<object>(left: e => e, right: b => b)
        );
    }

    [Fact]
    public void Encode_rejects_uninitialized_body()
    {
        Assert.Equal(
            new ControlEncodeError(ControlEncodeErrorKind.UninitializedBody),
            ControlCodec
                .Encode(new(ControlSubtype.DiscoveryRequest, default))
                .Match<object>(left: error => error, right: value => value)
        );
    }

    [Theory]
    [InlineData(184)]
    [InlineData(256)]
    public void Encode_returns_rejected_body_length(int length)
    {
        Assert.Equal(
            new ControlEncodeError(ControlEncodeErrorKind.InvalidBodyLength, length),
            ControlCodec
                .Encode(new(ControlSubtype.DiscoveryRequest, [.. new byte[length]]))
                .Match<object>(left: error => error, right: value => value)
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(185)]
    [InlineData(256)]
    public void Decode_returns_typed_length_error_and_try_adapter_returns_null(int length)
    {
        var bytes = new byte[length];
        var error = Assert.IsType<ControlDecodeError>(
            ControlCodec.Decode(bytes).Match<object>(left: value => value, right: value => value)
        );
        Assert.Equal(new ControlDecodeError(length), error);
        Assert.False(ControlCodec.TryDecode(bytes, out var result));
        Assert.Null(result);
    }
}
