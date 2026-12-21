using System.Text.Json.Nodes;
using NodaTime;
using Pulsas.MeshCore.Packets;

namespace Pulsas.TrafficGenerator.Simulation;

// Corrupt an actual hearing, never a stored row. Direct frames reach two reporting peers.
internal static class FaultTraffic
{
    public static IEnumerable<ObserverHearing> Generate(
        NetworkPacketGenerator network,
        int round,
        Instant at,
        Random random,
        int interval,
        CancellationToken cancellationToken
    )
    {
        var slot = round % 12;
        var frame = slot switch
        {
            0 or 4 => PacketCodec.Create(
                RouteType.Direct,
                PacketType.Advert,
                network.Advert("sender", at, 2).Payload.AsSpan()
            ),
            11 => PacketCodec.Create(RouteType.Direct, PacketType.Multipart, [0x03]),
            _ => PacketCodec.Create(
                RouteType.Direct,
                PacketType.GroupData,
                SensorTraffic.Packet(round % 8, at.ToDateTimeOffset(), 2)!.Payload.AsSpan()
            ),
        };
        foreach (
            var hearing in network.Transmit("sender", frame, at, random, round, cancellationToken)
        )
        {
            var raw = hearing.Raw;
            yield return slot switch
            {
                0 => hearing with { Raw = raw.SetItem(38, (byte)(raw[38] ^ 1)) },
                3 => hearing with { Raw = raw[..2] },
                4 => hearing with { Raw = raw.SetItem(0, (byte)(raw[0] | 0x40)) },
                5 => hearing with { Rssi = null, Snr = null },
                9 => hearing with { PublishDelayMilliseconds = interval + 500 },
                _ => hearing,
            };
        }
    }

    public static byte[] Report(ObserverIdentity observer, KaunasFixture.ScheduledReport report)
    {
        var slot = (report.CompletedRounds!.Value - 1) % 12;
        if (slot == 1)
        {
            return "{"u8.ToArray();
        }
        var bytes = ObserverReports.Packet(
            observer,
            slot == 2 ? "not-hex" : report.Raw,
            report.Timestamp!.Value,
            report.Rssi,
            report.Snr
        );
        if (slot != 6)
        {
            return bytes;
        }
        var json = JsonNode.Parse(bytes)!;
        json["timestamp"] = "not-a-time";
        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json);
    }
}
