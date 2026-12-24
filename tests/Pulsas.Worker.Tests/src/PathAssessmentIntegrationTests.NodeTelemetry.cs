using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private const string NodeTelemetryQuery = """
        query ($nodeId: ID!, $from: Instant!, $to: Instant!) {
          meshNodeTelemetry(nodeId: $nodeId, from: $from, to: $to) {
            from to intervalSeconds
            series {
              metric source kind unit observerId preferred
              latest { value sampledAt arrivedAt reporterNodeId }
              summary { sampleCount minimum maximum average change coveredSeconds utilizationPercent resets stateChanges lastValue }
              buckets { from to sampleCount minimum maximum average change coveredSeconds utilizationPercent resets stateChanges lastValue }
            }
          }
        }
        """;

    [PgmqFact]
    public async Task Node_telemetry_uses_sample_time_and_keeps_counters_sources_and_listeners_separate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var target = AdvertSigningKey.Generate();
        using var receiver = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        var to = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var start = to.AddHours(-6);
        var key = Convert.ToHexStringLower(target.PublicKey.AsSpan());
        async Task Deliver(int minute, object stats, int? arrival = null)
        {
            var report = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp = start.AddMinutes(minute),
                    stats,
                }
            );
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. report],
                    $"meshcore/TST/{key}/status",
                    "ws://a.invalid/mqtt",
                    start.AddMinutes(arrival ?? minute).AddSeconds(1)
                ),
                token
            );
            await using var db = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        await Deliver(-3000, new { supply_mv = 5000 });
        await Deliver(
            0,
            new
            {
                uptime_secs = 900,
                battery_mv = 4100,
                tx_air_secs = 10,
                rx_air_secs = 10,
                charging = false,
                packets_sent = 42,
                temperature_c = 0,
            }
        );
        await Deliver(
            20,
            new
            {
                uptime_secs = 2100,
                battery_mv = 4000,
                tx_air_secs = 70,
                rx_air_secs = 1211,
                charging = true,
                packets_sent = 42,
            }
        );
        await Deliver(10, new { uptime_secs = 1500, battery_mv = 3400 }, 21);
        await Deliver(30, new { uptime_secs = 0 });
        await Deliver(40, new { tx_air_secs = 80, packets_sent = 1 });
        await Deliver(45, new { tx_air_secs = 110, packets_sent = 5 });
        await Deliver(50, new { uptime_secs = 1200 });
        var signed = AdvertCodec.CreateSigned(
            target,
            (uint)start.ToUnixTimeSeconds(),
            Convert.FromHexString("844100000f06ff")
        );
        var payload = AdvertCodec
            .Encode(signed)
            .Match(left: _ => throw new InvalidOperationException(), right: value => value);
        var packet = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload)
        );
        var reception = await ReceiveAndProcessAsync(
            database,
            receiver,
            packet,
            start.AddMinutes(52),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            other,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload, [0x11])
            ),
            start.AddMinutes(53),
            token
        );
        await using var check = database.CreateDbContext();
        var node = await check.MeshNodes.SingleAsync(
            n => n.PublicKey == target.PublicKey.ToArray(),
            token
        );
        var listener = await check.MeshNodes.SingleAsync(
            n => n.PublicKey == receiver.PublicKey.ToArray(),
            token
        );
        var observer = await check
            .MeshPacketReceptions.Where(r => r.Id == reception)
            .Select(r => r.ObserverId)
            .SingleAsync(token);
        await check
            .Observers.Where(o => o.Id == observer)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.Name, "Valley listener"), token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        async Task<JsonElement[]> Read(Guid nodeId, DateTimeOffset from, DateTimeOffset end)
        {
            var result = await PostGraphqlQueryAsync(
                client,
                NodeTelemetryQuery,
                new
                {
                    nodeId,
                    from = from.UtcDateTime,
                    to = end.UtcDateTime,
                },
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result
                .GetProperty("data")
                .GetProperty("meshNodeTelemetry")
                .GetProperty("series")
                .EnumerateArray()
                .ToArray();
        }
        var rows = await Read(node.Id, to.AddDays(-1), to);
        JsonElement Find(string metric, string source = "OBSERVER_STATUS") =>
            rows.Single(r =>
                r.GetProperty("metric").GetString() == metric
                && r.GetProperty("source").GetString() == source
            );
        var battery = Find("BATTERY_VOLTAGE");
        Assert.True(battery.GetProperty("preferred").GetBoolean());
        Assert.Equal(4, battery.GetProperty("latest").GetProperty("value").GetDouble());
        Assert.Equal(
            start.AddMinutes(20),
            battery.GetProperty("latest").GetProperty("sampledAt").GetDateTimeOffset()
        );
        Assert.Equal(3.4, battery.GetProperty("summary").GetProperty("minimum").GetDouble());
        Assert.Equal(4.1, battery.GetProperty("summary").GetProperty("maximum").GetDouble());
        Assert.Equal(
            11.5 / 3,
            battery.GetProperty("summary").GetProperty("average").GetDouble(),
            9
        );
        Assert.Equal(
            listener.Id,
            Find("BATTERY_VOLTAGE", "SIGNED_SENSOR_ADVERT")
                .GetProperty("latest")
                .GetProperty("reporterNodeId")
                .GetGuid()
        );
        Assert.True(
            Find("TEMPERATURE", "SIGNED_SENSOR_ADVERT").GetProperty("preferred").GetBoolean()
        );
        Assert.Equal(
            0,
            Find("TEMPERATURE").GetProperty("summary").GetProperty("average").GetDouble()
        );
        Assert.Equal(1, Find("UPTIME").GetProperty("summary").GetProperty("resets").GetInt32());
        Assert.Equal(
            1,
            Find("CHARGING").GetProperty("summary").GetProperty("stateChanges").GetInt32()
        );
        Assert.Equal(
            4,
            Find("PACKETS_SENT").GetProperty("summary").GetProperty("change").GetDouble()
        );
        var tx = Find("TRANSMIT_AIRTIME").GetProperty("summary");
        Assert.Equal(90, tx.GetProperty("change").GetDouble());
        Assert.Equal(1500, tx.GetProperty("coveredSeconds").GetDouble());
        Assert.Equal(6, tx.GetProperty("utilizationPercent").GetDouble());
        var rx = Find("RECEIVE_AIRTIME").GetProperty("summary");
        Assert.Equal(2, rx.GetProperty("sampleCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, rx.GetProperty("utilizationPercent").ValueKind);
        Assert.Equal(observer, Find("SNR", "DIRECT_ADVERT").GetProperty("observerId").GetGuid());
        Assert.Equal(
            8.5,
            Find("SNR", "DIRECT_ADVERT").GetProperty("latest").GetProperty("value").GetDouble()
        );
        Assert.Equal(
            -75,
            Find("RSSI", "DIRECT_ADVERT").GetProperty("latest").GetProperty("value").GetDouble()
        );
        Assert.Equal(
            0,
            Find("SUPPLY_VOLTAGE").GetProperty("summary").GetProperty("sampleCount").GetInt32()
        );
        Assert.Empty(await Read(listener.Id, to.AddDays(-1), to));
        rows = await Read(node.Id, start.AddMinutes(20), start.AddMinutes(40));
        Assert.Equal(
            0,
            Find("PACKETS_SENT").GetProperty("summary").GetProperty("change").GetDouble()
        );
        Assert.Equal(
            1200,
            Find("PACKETS_SENT").GetProperty("summary").GetProperty("coveredSeconds").GetDouble()
        );
        Assert.Equal(
            1,
            Find("BATTERY_VOLTAGE").GetProperty("summary").GetProperty("sampleCount").GetInt32()
        );
        Assert.Equal(1, Find("UPTIME").GetProperty("summary").GetProperty("resets").GetInt32());
        rows = await Read(node.Id, start.AddMinutes(35), start.AddMinutes(45));
        Assert.Equal(
            JsonValueKind.Null,
            Find("TRANSMIT_AIRTIME").GetProperty("summary").GetProperty("change").ValueKind
        );
        Assert.Equal(
            JsonValueKind.Null,
            Find("PACKETS_SENT").GetProperty("summary").GetProperty("coveredSeconds").ValueKind
        );
        rows = await Read(node.Id, to.AddHours(-1), to);
        Assert.NotEmpty(rows);
        Assert.All(rows, row =>
        {
            Assert.Equal(0, row.GetProperty("summary").GetProperty("sampleCount").GetInt32());
            Assert.Equal(
                JsonValueKind.Null,
                row.GetProperty("summary").GetProperty("lastValue").ValueKind
            );
            Assert.All(row.GetProperty("buckets").EnumerateArray(), bucket =>
                Assert.Equal(0, bucket.GetProperty("sampleCount").GetInt32())
            );
        });
        Assert.Equal(
            8.5,
            Find("SNR", "DIRECT_ADVERT").GetProperty("latest").GetProperty("value").GetDouble()
        );
        Assert.Equal(
            4,
            Find("BATTERY_VOLTAGE").GetProperty("latest").GetProperty("value").GetDouble()
        );
        rows = await Read(node.Id, to.AddDays(-30), to);
        Assert.Equal(
            5,
            Find("SUPPLY_VOLTAGE").GetProperty("summary").GetProperty("average").GetDouble()
        );
        Assert.Equal(
            90,
            Find("TRANSMIT_AIRTIME")
                .GetProperty("buckets")
                .EnumerateArray()
                .Sum(b =>
                    b.GetProperty("change").ValueKind == JsonValueKind.Null
                        ? 0
                        : b.GetProperty("change").GetDouble()
                )
        );
        if (Environment.GetEnvironmentVariable("PULSAS_TELEMETRY_WEB_SMOKE") == "1")
        {
            await RunWebSmokeAsync(
                gateway.Urls.Single(),
                "telemetry-live-smoke.mjs",
                node.Id,
                token
            );
        }
        var compaction = new TelemetryCompactionManager(database, new("02:00:00"));
        var result = await compaction.MaintainAsync(
            new(node.Id, new(Instant.FromDateTimeOffset(to), true)),
            token
        );
        Assert.True(result.Pruned > 0);
        Assert.False(await check.DeviceMeasurements.AnyAsync(token));
        foreach (var days in new[] { 1, 7, 30 })
        {
            rows = await Read(node.Id, to.AddDays(-days), to);
            Assert.Equal(
                11.5 / 3,
                Find("BATTERY_VOLTAGE").GetProperty("summary").GetProperty("average").GetDouble(),
                8
            );
            Assert.Equal(
                6,
                Find("TRANSMIT_AIRTIME")
                    .GetProperty("summary")
                    .GetProperty("utilizationPercent")
                    .GetDouble()
            );
            Assert.Equal(1, Find("UPTIME").GetProperty("summary").GetProperty("resets").GetInt32());
            Assert.Equal(
                listener.Id,
                Find("BATTERY_VOLTAGE", "SIGNED_SENSOR_ADVERT")
                    .GetProperty("latest")
                    .GetProperty("reporterNodeId")
                    .GetGuid()
            );
        }
    }
}
