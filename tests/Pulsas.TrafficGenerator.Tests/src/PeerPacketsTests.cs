using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Packets;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class PeerPacketsTests
{
    private const uint Timestamp = 1_760_000_000;

    [Fact]
    public void Pair_secrets_are_stable_and_order_independent()
    {
        var first = PeerPackets.SharedSecret("sender", "listener");
        var second = PeerPackets.SharedSecret("listener", "sender");
        var other = PeerPackets.SharedSecret("sender", "backup");

        Assert.Equal(32, first.Length);
        Assert.Equal(first.ToArray(), second.ToArray());
        Assert.NotEqual(first.ToArray(), other.ToArray());
        Assert.Throws<ArgumentException>(() => PeerPackets.SharedSecret("sender", "sender"));
        Assert.Throws<ArgumentException>(() => PeerPackets.SharedSecret(" ", "listener"));
    }

    [Fact]
    public void Sealed_payloads_roundtrip_and_reject_tampering_or_the_wrong_pair()
    {
        var secret = PeerPackets.SharedSecret("sender", "listener");
        var plaintext = Encoding.UTF8.GetBytes("synthetic peer payload with a reply tag");
        var sealedPayload = PeerPackets.Seal(secret.AsSpan(), plaintext);

        Assert.True(
            PeerPackets.TryOpen(secret.AsSpan(), sealedPayload.AsSpan(), out var opened),
            "The synthetic pair secret must open its own payload."
        );
        Assert.Equal(plaintext, opened.AsSpan(..plaintext.Length).ToArray());
        Assert.Equal(0, (sealedPayload.Length - PeerPackets.MacLength) % PeerPackets.BlockLength);
        foreach (var value in opened.AsSpan(plaintext.Length))
        {
            Assert.Equal((byte)0, value);
        }

        var tampered = sealedPayload.SetItem(
            sealedPayload.Length - 1,
            (byte)(sealedPayload[^1] ^ 1)
        );
        Assert.False(PeerPackets.TryOpen(secret.AsSpan(), tampered.AsSpan(), out _));

        var other = PeerPackets.SharedSecret("sender", "backup");
        Assert.False(PeerPackets.TryOpen(other.AsSpan(), sealedPayload.AsSpan(), out _));
        Assert.Throws<ArgumentException>(() => PeerPackets.Seal(secret.AsSpan(..16), plaintext));
    }

    [Fact]
    public void Sealing_uses_the_group_text_block_transform_and_mac()
    {
        var secret = PeerPackets.SharedSecret("sender", "listener");
        var plaintext = new byte[16];
        plaintext[0] = 1;
        plaintext[5] = 2;
        plaintext[15] = 3;

        var sealedPayload = PeerPackets.Seal(secret.AsSpan(), plaintext);

        using var aes = Aes.Create();
        aes.Key = secret.AsSpan(..16).ToArray();
        var ciphertext = aes.EncryptEcb(plaintext, PaddingMode.None);
        var mac = HMACSHA256.HashData(secret.AsSpan(), ciphertext);
        Assert.Equal(
            [.. mac.AsSpan(..PeerPackets.MacLength), .. ciphertext],
            sealedPayload.ToArray()
        );
    }

    [Fact]
    public void Text_payloads_match_the_plain_message_layout()
    {
        var payload = PeerPackets.Text(Timestamp, 2, "Sveiki, Rūta! 🦗");

        Assert.Equal(Timestamp, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan()));
        Assert.Equal(2, payload[4]);
        Assert.Equal(
            "Sveiki, Rūta! 🦗",
            Encoding.UTF8.GetString(payload.AsSpan(5, payload.Length - 6))
        );
        Assert.Equal((byte)0, payload[^1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => PeerPackets.Text(Timestamp, 4, "attempt"));
        Assert.Throws<ArgumentException>(() => PeerPackets.Text(Timestamp, 0, "a\0b"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PeerPackets.Text(Timestamp, 0, ""));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PeerPackets.Text(Timestamp, 0, new string('x', PeerPackets.MaximumTextLength + 1))
        );
    }

    [Fact]
    public void Text_acknowledgment_checksums_follow_the_protocol_derivation()
    {
        var senderKey = SHA256.HashData(Encoding.UTF8.GetBytes("synthetic sender key"));
        var plaintext = PeerPackets.Text(Timestamp, 1, "Ping. Awaiting a reply.");
        var bytes = plaintext.ToArray();
        var end = Array.IndexOf(bytes, (byte)0, 5);
        var material = new byte[end + senderKey.Length];
        bytes.AsSpan(..end).CopyTo(material);
        senderKey.CopyTo(material.AsSpan(end));
        var expected = SHA256.HashData(material).AsSpan(..4).ToArray();

        Assert.Equal(
            expected,
            PeerPackets.TextAckChecksum(plaintext.AsSpan(), senderKey).ToArray()
        );
        Assert.NotEqual(
            PeerPackets.TextAckChecksum(plaintext.AsSpan(), senderKey).ToArray(),
            PeerPackets
                .TextAckChecksum(PeerPackets.Text(Timestamp, 0, "Ping.").AsSpan(), senderKey)
                .ToArray()
        );
        Assert.Throws<ArgumentException>(() =>
            PeerPackets.TextAckChecksum([1, 2, 3, 4, 5], senderKey)
        );
    }

    [Fact]
    public void Transport_codes_authenticate_the_type_and_payload()
    {
        var payload = new byte[] { 0x11, 0x22, 0x33 };
        var codes = PeerPackets.TransportCodes(PacketType.Request, "#lt", payload);
        var scopeKey = SHA256.HashData(Encoding.UTF8.GetBytes("#lt")).AsSpan(..16).ToArray();
        var expected = HMACSHA256.HashData(scopeKey, new byte[] { 0, 0x11, 0x22, 0x33 });

        Assert.Equal(4, codes.Length);
        Assert.Equal(expected.AsSpan(..2).ToArray(), codes.AsSpan(..2).ToArray());
        Assert.Equal(0, codes[2]);
        Assert.Equal(0, codes[3]);
        Assert.NotEqual((byte)0, codes[0]);
        Assert.NotEqual(
            codes.ToArray(),
            PeerPackets.TransportCodes(PacketType.Text, "#lt", payload).ToArray()
        );
        Assert.NotEqual(
            codes.ToArray(),
            PeerPackets.TransportCodes(PacketType.Request, "#pl", payload).ToArray()
        );
    }

    [Fact]
    public void Path_bodies_use_the_encoded_length_two_byte_prefix_and_extra_type()
    {
        var body = PeerPackets.PathBody(2, [0xAA, 0xBB, 0xCC, 0xDD], PacketType.Ack, [1, 2, 3, 4]);

        Assert.Equal((byte)((1 << 6) | 2), body[0]);
        Assert.Equal(
            new byte[] { (1 << 6) | 2, 0xAA, 0xBB, 0xCC, 0xDD, (byte)PacketType.Ack, 1, 2, 3, 4 },
            body.ToArray()
        );
        Assert.Throws<ArgumentException>(() =>
            PeerPackets.PathBody(2, [1, 2, 3], PacketType.Ack, [1])
        );
        Assert.Throws<ArgumentException>(() => PeerPackets.PathBody(2, [1, 2], PacketType.Ack, []));
    }

    [Fact]
    public void Datagrams_preserve_hashes_path_transport_codes_and_opaque_payload()
    {
        var secret = PeerPackets.SharedSecret("sender", "listener");
        var sealedPayload = PeerPackets.Seal(secret.AsSpan(), [1, 2, 3]);
        var path = new byte[] { 0x10, 0x11 };

        var packet = PeerPackets.Datagram(
            PacketType.Request,
            RouteType.TransportDirect,
            0x21,
            0x42,
            sealedPayload.AsSpan(),
            path,
            2,
            [0xAA, 0xBB, 0, 0]
        );

        Assert.Equal(PacketType.Request, packet.PacketType);
        Assert.Equal(RouteType.TransportDirect, packet.RouteType);
        Assert.Equal(0x21, packet.Payload[0]);
        Assert.Equal(0x42, packet.Payload[1]);
        Assert.Equal(sealedPayload.ToArray(), packet.Payload.AsSpan()[2..].ToArray());
        Assert.Equal(path, packet.Path.ToArray());
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0, 0 }, packet.TransportCodes.ToArray());

        var anonymous = PeerPackets.AnonymousRequest(
            0x21,
            Enumerable.Range(1, 32).Select(value => (byte)value).ToArray(),
            sealedPayload.AsSpan(),
            RouteType.Flood
        );
        Assert.Equal(PacketType.AnonymousRequest, anonymous.PacketType);
        Assert.Equal(0x21, anonymous.Payload[0]);
        Assert.Equal(32, anonymous.Payload.Length - 1 - sealedPayload.Length);
        Assert.Equal(sealedPayload.ToArray(), anonymous.Payload.AsSpan()[33..].ToArray());
    }

    [Fact]
    public void Ack_packets_use_the_normal_ack_codec()
    {
        var packet = PeerPackets.Ack([1, 2, 3, 4], RouteType.Direct, [0x10, 0x11], 2);

        Assert.Equal(PacketType.Ack, packet.PacketType);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, packet.Payload.ToArray());
        Assert.Throws<ArgumentException>(() => PeerPackets.Ack([1, 2, 3], RouteType.Direct));
    }
}
