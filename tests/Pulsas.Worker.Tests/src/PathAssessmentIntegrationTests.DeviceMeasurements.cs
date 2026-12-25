using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NodaTime;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Persistence;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Telemetry.DeviceMetric;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private class ConcurrentSample : PauseContentSave
    {
        public int Conflicts { get; private set; }

        public override Task SaveChangesFailedAsync(
            DbContextErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData.Exception is DbUpdateException error
                && PostgresWriteErrors.MeasurementConflict(error)
            )
            {
                Conflicts++;
            }
            return Task.CompletedTask;
        }
    }

    [PgmqFact]
    public async Task Device_measurements_separate_status_and_signed_samples_without_counting_hearings()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var target = AdvertSigningKey.Generate();
        using var listener = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        var at = DateTimeOffset.FromUnixTimeSeconds(
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300
        );
        var key = Convert.ToHexStringLower(target.PublicKey.AsSpan());
        var receiver = new ReportReceiver(database, Options.Create(database.Options));
        async Task Deliver(
            int offset,
            int arrival,
            object stats,
            string broker = "a",
            params IInterceptor[] interceptors
        )
        {
            var report = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp = at.AddSeconds(offset),
                    stats,
                }
            );
            await receiver.ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. report],
                    $"meshcore/TST/{key}/status",
                    $"ws://{broker}.invalid/mqtt",
                    at.AddSeconds(arrival)
                ),
                token
            );
            await using var db = database.CreateDbContext(interceptors);
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        var first = new
        {
            battery_mv = 4100,
            battery_percent = 0,
            charging = false,
            supply_mv = 5000,
            temperature_c = 0,
            uptime_secs = 900,
            noise_floor = -110,
            errors = 2,
            queue_len = 0,
            tx_air_secs = 113,
            rx_air_secs = 178,
            recv_errors = 3,
            packets_sent = 24,
            packets_recv = 35,
            flood_tx = 20,
            direct_tx = 4,
            flood_rx = 30,
            direct_rx = 5,
        };
        await Deliver(0, 1, first);
        await Deliver(0, 2, first, "b");
        await Deliver(20, 21, new { uptime_secs = 0, battery_mv = 3750 });
        var late = new
        {
            uptime_secs = 910,
            battery_mv = 3975,
            battery_percent = 110,
        };
        // Let one claim commit both metrics before the stale insert. Simultaneous inserts
        // can deadlock instead of exercising the unique-sample conflict retry.
        var concurrent = new ConcurrentSample();
        var stale = Deliver(10, 22, late, "a", concurrent);
        try
        {
            await concurrent.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await Deliver(10, 22, late, "b");
        }
        finally
        {
            concurrent.Release.TrySetResult();
            await stale;
        }
        Assert.Equal(1, concurrent.Conflicts);
        await using (var source = NpgsqlDataSource.Create(database.ConnectionString))
        {
            var settings = database.Options;
            Assert.Equal(5L, await CountAsync(source, $"pgmq.a_{settings.IngestionQueue}", token));
            Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.IngestionQueue}", token));
            Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.QuarantineQueue}", token));
        }
        await Deliver(
            30,
            31,
            new
            {
                uptime_secs = -1,
                battery_mv = "missing",
                sent = 1.5,
            }
        );
        await Deliver(20, 32, new { uptime_secs = 40, charging = true });

        byte[] Advert(int seconds, string hex)
        {
            var advert = AdvertCodec.CreateSigned(
                target,
                (uint)at.AddSeconds(seconds).ToUnixTimeSeconds(),
                Convert.FromHexString(hex)
            );
            var payload = AdvertCodec
                .Encode(advert)
                .Match(left: _ => throw new InvalidOperationException(), right: value => value);
            return PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload)
            );
        }
        var signed = Advert(0, "844100000f06ff");
        await ReceiveAsync(
            database,
            listener,
            signed,
            Guid.CreateVersion7(),
            at.AddSeconds(35),
            token
        );
        await using (var work = database.CreateDbContext())
        {
            var failure = CreateProcessor(database, work, failAfterAssessment: true);
            Assert.True(await failure.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await failure.ProcessNextAsync(database.Options.ContentQueue, token));
        }
        await using (var retry = database.CreateDbContext())
        {
            Assert.False(await retry.DeviceMeasurements.AnyAsync(x => x.ContentId != null, token));
            Assert.True(
                await CreateProcessor(database, retry)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
        await ReceiveAndProcessAsync(database, other, signed, at.AddSeconds(36), token);
        await ReceiveAndProcessAsync(
            database,
            other,
            Advert(-10, "84410000000000"),
            at.AddSeconds(37),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            other,
            Advert(0, "844100a00fffff"),
            at.AddSeconds(38),
            token
        );
        var forged = Advert(40, "844100000f06ff");
        forged[^1] ^= 1;
        await ReceiveAndProcessAsync(database, listener, forged, at.AddSeconds(41), token);
        await ReceiveAndProcessAsync(
            database,
            listener,
            Advert(3600, "844100000f06ff"),
            at.AddSeconds(42),
            token
        );

        await using var check = database.CreateDbContext();
        var observer = await check.Observers.SingleAsync(
            o => o.PublicKey == target.PublicKey.ToArray(),
            token
        );
        Assert.Equal(0, observer.DeviceUptimeSeconds);
        Assert.Equal(Instant.FromDateTimeOffset(at.AddSeconds(30)), observer.LastStatusAt);
        var node = await check.MeshNodes.SingleAsync(n => n.PublicKey == observer.PublicKey, token);
        Assert.Equal("A", node.Name);
        Assert.Equal(at.ToUnixTimeSeconds(), node.AdvertMetadataTimestamp);
        var reporter = await check.MeshNodes.SingleAsync(
            n => n.PublicKey == listener.PublicKey.ToArray(),
            token
        );
        var rows = await check.DeviceMeasurements.OrderBy(x => x.SampledAt).ToArrayAsync(token);
        Assert.All(rows, row => Assert.Equal(node.Id, row.NodeId));
        var status = rows.Where(x => x.Source == MeasurementSource.ObserverStatus).ToArray();
        Assert.All(status, row =>
        {
            Assert.Equal(node.Id, row.ReporterNodeId);
            Assert.Null(row.ContentId);
        });
        var start = Instant.FromDateTimeOffset(at);
        var snapshot = status
            .Where(x => x.SampledAt == start)
            .ToDictionary(x => x.Metric, x => x.Value);
        Assert.Equal(18, snapshot.Count);
        Assert.Equal(4.1m, snapshot[BatteryVoltage]);
        Assert.Equal(5, snapshot[SupplyVoltage]);
        Assert.Equal(0, snapshot[BatteryLevel]);
        Assert.Equal(0, snapshot[QueueLength]);
        Assert.Equal(0, snapshot[Temperature]);
        Assert.Equal(-110, snapshot[NoiseFloor]);
        Assert.Equal(113, snapshot[TransmitAirtime]);
        Assert.Equal(178, snapshot[ReceiveAirtime]);
        Assert.Equal(3, snapshot[ReceiveErrors]);
        Assert.Equal(2, snapshot[ErrorFlags]);
        Assert.Equal(24, snapshot[PacketsSent]);
        Assert.Equal(35, snapshot[PacketsReceived]);
        Assert.Equal(20, snapshot[FloodSent]);
        Assert.Equal(4, snapshot[DirectSent]);
        Assert.Equal(30, snapshot[FloodReceived]);
        Assert.Equal(5, snapshot[DirectReceived]);
        Assert.Equal(23, status.Length);
        Assert.Equal([900m, 910m, 0m], status.Where(x => x.Metric == Uptime).Select(x => x.Value));
        Assert.Equal([0m, 1m], status.Where(x => x.Metric == Charging).Select(x => x.Value));
        var volts = status.Where(x => x.Metric == BatteryVoltage).ToArray();
        Assert.Equal([4.1m, 3.975m, 3.75m], volts.Select(x => x.Value));
        Assert.Equal(start + Duration.FromSeconds(1), volts[0].ArrivedAt);
        Assert.Equal(start + Duration.FromSeconds(22), volts[1].ArrivedAt);
        var sensor = rows.Where(x => x.Source == MeasurementSource.SignedSensorAdvert).ToArray();
        Assert.Equal(5, sensor.Length);
        Assert.Equal(3, sensor.Select(x => x.ContentId).Distinct().Count());
        var heard = sensor.Where(x => x.ReporterNodeId == reporter.Id).ToArray();
        Assert.Equal(2, heard.Length);
        Assert.All(heard, row =>
        {
            Assert.Equal(start, row.SampledAt);
            Assert.Equal(start + Duration.FromSeconds(35), row.ArrivedAt);
        });
        Assert.Equal(3.84m, heard.Single(x => x.Metric == BatteryVoltage).Value);
        Assert.Equal(-2.5m, heard.Single(x => x.Metric == Temperature).Value);
        Assert.Equal(0m, sensor.Single(x => x.SampledAt < start).Value);
        Assert.Equal(
            6,
            await check.MeshPacketReceptions.CountAsync(x => x.Signal.Rssi == -75, token)
        );
    }
}
