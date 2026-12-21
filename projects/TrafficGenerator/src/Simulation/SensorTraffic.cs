using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Packets;

namespace Pulsas.TrafficGenerator.Simulation;

// Synthetic GRP_DATA telemetry.
//
// Wire format (MeshCore 81dbae592ffad40b4212bc0b37e82b38da08f4bc):
// - docs/payloads.md "Group datagram", src/Packet.h and
//   src/helpers/BaseChatMesh.cpp: channel hash, then encrypted
//   data_type (uint16 LE), data_len (uint8), blob.
// - src/Utils.cpp encryptThenMAC: AES-128-ECB with the channel key, zero
//   padded to a 16-byte block, and HMAC-SHA256 over the ciphertext with the
//   32-byte channel secret; the first two MAC bytes precede the ciphertext.
// - docs/number_allocations.md: 0xFFFF is MeshCore's DATA_TYPE_DEV, the
//   unregistered developer range for group datagrams.
//
// Application format: the blob is a CayenneLPP frame using TELEM_CHANNEL_SELF
// (channel 1, src/helpers/SensorManager.h) with GPS (136), temperature (103),
// relative humidity (104), voltage (116), switch (142) and generic sensor (100,
// uptime seconds) entries. Field sizes and big-endian scaling follow
// src/helpers/sensors/LPPDataHelpers.h.
//
// MeshCore standardizes only the generic data_type/data_len/blob wrapper; it has
// no standard GRP_DATA telemetry application. Pulsas ingestion exposes only the
// GroupData packet type and channel hash, so these readings stay opaque group
// data and must not be surfaced as decoded telemetry.
public static class SensorTraffic
{
    private const int CycleRounds = 32;
    private const int FastThrough = 7;
    private const int SlowThrough = 19;
    private const int ResumeFrom = 24;

    private const string ChannelName = "#test";
    private const string TransportScope = "#lt";
    private const ushort ApplicationDataType = 0xFFFF;

    private const byte LppChannel = 1;
    private const byte LppGenericSensor = 100;
    private const byte LppTemperature = 103;
    private const byte LppRelativeHumidity = 104;
    private const byte LppVoltage = 116;
    private const byte LppGps = 136;
    private const byte LppSwitch = 142;

    // Synthetic public channel; not a credential. Mirrors GroupChannelKey.FromHashtag.
    private static readonly byte[] ChannelKey = SHA256.HashData(
        Encoding.UTF8.GetBytes(ChannelName)
    )[..16];
    private static readonly byte[] MacKey = [.. ChannelKey, .. new byte[16]];
    private static readonly byte ChannelHash = SHA256.HashData(ChannelKey)[0];

    public static MeshCorePacket? Packet(int round, DateTimeOffset at, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(round);
        if (width is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                "Path width must be 1, 2 or 3."
            );
        }

        if (at.ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                at,
                "Timestamp must fit an unsigned Unix-second value."
            );
        }

        // GRP_DATA has no timestamp field, so `at` is validated but not encoded.
        if (!IsScheduled(round))
        {
            return null;
        }

        var payload = EncodeGroupData(CayenneFrame(ReadingFor(round)));
        return PacketCodec.Create(
            RouteType.TransportFlood,
            PacketType.GroupData,
            payload,
            pathWidth: width,
            transportCodes: ConversationPackets.ScopeTransportCodes(
                TransportScope,
                payload,
                PacketType.GroupData
            )
        );
    }

    private static bool IsScheduled(int round)
    {
        // Fast every-round reports, then half rate, a deliberate outage, and recovery.
        var slot = round % CycleRounds;
        return slot <= FastThrough || (slot <= SlowThrough && slot % 2 == 0) || slot >= ResumeFrom;
    }

    private static Reading ReadingFor(int round) =>
        new(
            Latitude: 549_000 + round % 10,
            Longitude: 239_000 + round % 7,
            AltitudeCentimeters: 8_000 + round % 5,
            TemperatureTenths: 175 + round % 12 * 5,
            HumidityHalfPercent: (byte)(84 + round % 17),
            BatteryCentivolts: (ushort)(405 - round % 20 * 3),
            Charging: round % 24 >= 18,
            UptimeSeconds: (uint)Math.Min(uint.MaxValue, 1_000_000L + round * 60L)
        );

    private static byte[] CayenneFrame(Reading reading) =>
        [
            LppChannel,
            LppGps,
            .. BigEndian(reading.Latitude, 3),
            .. BigEndian(reading.Longitude, 3),
            .. BigEndian(reading.AltitudeCentimeters, 3),
            LppChannel,
            LppTemperature,
            .. BigEndian(reading.TemperatureTenths, 2),
            LppChannel,
            LppRelativeHumidity,
            reading.HumidityHalfPercent,
            LppChannel,
            LppVoltage,
            .. BigEndian(reading.BatteryCentivolts, 2),
            LppChannel,
            LppSwitch,
            reading.Charging ? (byte)1 : (byte)0,
            LppChannel,
            LppGenericSensor,
            .. BigEndian(reading.UptimeSeconds, 4),
        ];

    private static byte[] EncodeGroupData(ReadOnlySpan<byte> blob)
    {
        byte[] plaintext = new byte[(3 + blob.Length + 15) / 16 * 16];
        BinaryPrimitives.WriteUInt16LittleEndian(plaintext, ApplicationDataType);
        plaintext[2] = checked((byte)blob.Length);
        blob.CopyTo(plaintext.AsSpan(3));

        using var aes = Aes.Create();
        aes.Key = ChannelKey;
        var ciphertext = aes.EncryptEcb(plaintext, PaddingMode.None);
        var mac = HMACSHA256.HashData(MacKey, ciphertext);
        return [ChannelHash, mac[0], mac[1], .. ciphertext];
    }

    // CayenneLPP encodes numeric fields most-significant byte first.
    private static byte[] BigEndian(long value, int size)
    {
        byte[] bytes = new byte[size];
        for (var index = 0; index < size; index++)
        {
            bytes[size - 1 - index] = (byte)(value >> (8 * index));
        }

        return bytes;
    }

    private readonly record struct Reading(
        int Latitude,
        int Longitude,
        int AltitudeCentimeters,
        int TemperatureTenths,
        byte HumidityHalfPercent,
        ushort BatteryCentivolts,
        bool Charging,
        uint UptimeSeconds
    );
}
