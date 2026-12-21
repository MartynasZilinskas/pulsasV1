using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class SensorTrafficTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
    private const string Channel = "#test";

    [Fact]
    public void Reports_faster_then_slower_then_pause_then_resume()
    {
        Assert.All(Enumerable.Range(0, 9), round =>
            Assert.NotNull(SensorTraffic.Packet(round, At, 2))
        );
        Assert.Null(SensorTraffic.Packet(9, At, 2));
        Assert.All(new[] { 10, 12, 14, 16, 18 }, round =>
            Assert.NotNull(SensorTraffic.Packet(round, At, 2))
        );
        Assert.All(new[] { 11, 13, 15, 17, 19 }, round =>
            Assert.Null(SensorTraffic.Packet(round, At, 2))
        );
        Assert.All(Enumerable.Range(20, 4), round =>
            Assert.Null(SensorTraffic.Packet(round, At, 2))
        );
        Assert.All(Enumerable.Range(24, 8), round =>
            Assert.NotNull(SensorTraffic.Packet(round, At, 2))
        );
        Assert.NotNull(SensorTraffic.Packet(32, At, 2));
    }

    [Fact]
    public void Packet_is_a_scoped_transport_flood_group_data_packet()
    {
        var packet = Assert.IsType<MeshCorePacket>(SensorTraffic.Packet(0, At, 2));

        Assert.Equal(RouteType.TransportFlood, packet.RouteType);
        Assert.Equal(PacketType.GroupData, packet.PacketType);
        Assert.Equal(0, packet.PathCount);
        Assert.Empty(packet.Path);
        Assert.Equal(2, packet.PathWidth);
        Assert.Equal(4, packet.TransportCodes.Length);
        Assert.Equal(0, packet.TransportCodes[2]);
        Assert.Equal(0, packet.TransportCodes[3]);
        using var key = GroupChannelKey.FromHashtag(Channel);
        Assert.Equal(key.ChannelHash, packet.Payload[0]);
    }

    [Fact]
    public void Payload_matches_an_independent_OpenSSL_and_Python_vector()
    {
        // Independent OpenSSL AES-128-ECB plus Python hashlib/hmac vector for round 0.
        var packet = Assert.IsType<MeshCorePacket>(SensorTraffic.Packet(0, At, 2));
        Assert.Equal(
            "d9fdefbdc278539b73583cda94ce03dca96b9bf163da9e75769133d39569f7f649fec090fd22826e2e4eced0f1a70d15a924a0",
            Convert.ToHexStringLower(packet.Payload.AsSpan())
        );
        Assert.Equal(new byte[] { 0x21, 0x67, 0, 0 }, packet.TransportCodes.ToArray());
        Assert.Equal("d9", Convert.ToHexStringLower(packet.Payload.AsSpan()[..1]));
    }

    [Fact]
    public void Compatible_group_data_and_CayenneLPP_decoder_roundtrips_all_readings()
    {
        Assert.Equal(
            new Reading(549_000, 239_000, 8_000, 175, 84, 405, false, 1_000_000),
            Decode(SensorTraffic.Packet(0, At, 2))
        );
        Assert.Equal(
            new Reading(549_001, 239_001, 8_001, 180, 85, 402, false, 1_000_060),
            Decode(SensorTraffic.Packet(1, At, 2))
        );
        Assert.Equal(
            new Reading(549_008, 239_004, 8_003, 205, 85, 351, true, 1_001_080),
            Decode(SensorTraffic.Packet(18, At, 2))
        );
    }

    [Fact]
    public void Compatible_decoder_rejects_tampering_and_a_wrong_channel()
    {
        var packet = Assert.IsType<MeshCorePacket>(SensorTraffic.Packet(0, At, 2));

        var changedMac = packet.Payload.SetItem(1, (byte)(packet.Payload[1] ^ 1));
        Assert.Throws<InvalidDataException>(() =>
            Decode(WithPayload(packet, changedMac.ToArray()))
        );
        var changedCiphertext = packet.Payload.SetItem(3, (byte)(packet.Payload[3] ^ 1));
        Assert.Throws<InvalidDataException>(() =>
            Decode(WithPayload(packet, changedCiphertext.ToArray()))
        );
        Assert.Throws<InvalidDataException>(() => Decode(packet, "#other"));
    }

    [Fact]
    public void Packet_is_deterministic_and_validates_its_boundary_inputs()
    {
        Assert.Equal(
            SensorTraffic.Packet(3, At, 1)!.Payload.ToArray(),
            SensorTraffic.Packet(3, At, 3)!.Payload.ToArray()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() => SensorTraffic.Packet(-1, At, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => SensorTraffic.Packet(0, At, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SensorTraffic.Packet(0, At, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SensorTraffic.Packet(0, DateTimeOffset.FromUnixTimeSeconds(-1), 2)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SensorTraffic.Packet(0, DateTimeOffset.FromUnixTimeSeconds(4_294_967_296), 2)
        );
        Assert.NotNull(SensorTraffic.Packet(1_000_000, At, 2));
    }

    private static MeshCorePacket WithPayload(MeshCorePacket packet, byte[] payload) =>
        packet with
        {
            Payload = [.. payload],
        };

    // Independent decoder: MeshCore group datagram plus the synthetic CayenneLPP
    // application described in SensorTraffic.
    private static Reading Decode(MeshCorePacket? packet, string channel = Channel)
    {
        var value = Assert.IsType<MeshCorePacket>(packet);
        var channelKey = SHA256.HashData(Encoding.UTF8.GetBytes(channel))[..16];
        var channelHash = SHA256.HashData(channelKey)[0];
        if (value.Payload[0] != channelHash)
        {
            throw new InvalidDataException("Channel hash mismatch.");
        }

        var ciphertext = value.Payload.AsSpan()[3..].ToArray();
        var macKey = new byte[32];
        channelKey.CopyTo(macKey, 0);
        var mac = HMACSHA256.HashData(macKey, ciphertext);
        if (
            !CryptographicOperations.FixedTimeEquals(mac.AsSpan(0, 2), value.Payload.AsSpan()[1..3])
        )
        {
            throw new InvalidDataException("MAC mismatch.");
        }

        using var aes = Aes.Create();
        aes.Key = channelKey;
        var plaintext = aes.DecryptEcb(ciphertext, PaddingMode.None);
        if (BinaryPrimitives.ReadUInt16LittleEndian(plaintext) != 0xFFFF)
        {
            throw new InvalidDataException("Unexpected application data type.");
        }

        var length = plaintext[2];
        if (plaintext.AsSpan(3 + length).ToArray().Any(item => item != 0))
        {
            throw new InvalidDataException("Non-zero group data padding.");
        }

        return DecodeCayenneLpp(plaintext.AsSpan(3, length));
    }

    private static Reading DecodeCayenneLpp(ReadOnlySpan<byte> blob)
    {
        int? latitude = null,
            longitude = null,
            altitude = null,
            temperature = null,
            humidity = null,
            voltage = null,
            charging = null;
        uint? uptime = null;
        var offset = 0;
        while (offset < blob.Length)
        {
            if (Take(blob, ref offset, 1)[0] != 1)
            {
                throw new InvalidDataException("Unexpected CayenneLPP channel.");
            }

            switch (Take(blob, ref offset, 1)[0])
            {
                case 136:
                    latitude = ReadSigned(Take(blob, ref offset, 3));
                    longitude = ReadSigned(Take(blob, ref offset, 3));
                    altitude = ReadSigned(Take(blob, ref offset, 3));
                    break;
                case 103:
                    temperature = ReadSigned(Take(blob, ref offset, 2));
                    break;
                case 104:
                    humidity = Take(blob, ref offset, 1)[0];
                    break;
                case 116:
                    voltage = (int)ReadUnsigned(Take(blob, ref offset, 2));
                    break;
                case 142:
                    charging = Take(blob, ref offset, 1)[0];
                    break;
                case 100:
                    uptime = ReadUnsigned(Take(blob, ref offset, 4));
                    break;
                default:
                    throw new InvalidDataException("Unknown CayenneLPP type.");
            }
        }

        return new(
            latitude ?? throw new InvalidDataException("Missing position."),
            longitude ?? throw new InvalidDataException("Missing longitude."),
            altitude ?? throw new InvalidDataException("Missing altitude."),
            temperature ?? throw new InvalidDataException("Missing temperature."),
            humidity ?? throw new InvalidDataException("Missing humidity."),
            voltage ?? throw new InvalidDataException("Missing voltage."),
            charging switch
            {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("Invalid charging state."),
            },
            uptime ?? throw new InvalidDataException("Missing uptime.")
        );
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> blob, ref int offset, int size)
    {
        if (offset + size > blob.Length)
        {
            throw new InvalidDataException("Truncated CayenneLPP field.");
        }

        var value = blob.Slice(offset, size);
        offset += size;
        return value;
    }

    private static int ReadSigned(ReadOnlySpan<byte> bytes)
    {
        var value = 0;
        foreach (var item in bytes)
        {
            value = (value << 8) | item;
        }

        var sign = 1 << (bytes.Length * 8 - 1);
        return (value & sign) == 0 ? value : value - (1 << (bytes.Length * 8));
    }

    private static uint ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        uint value = 0;
        foreach (var item in bytes)
        {
            value = (value << 8) | item;
        }

        return value;
    }

    private readonly record struct Reading(
        int Latitude,
        int Longitude,
        int AltitudeCentimeters,
        int TemperatureTenths,
        int HumidityHalfPercent,
        int BatteryCentivolts,
        bool Charging,
        uint UptimeSeconds
    );
}
