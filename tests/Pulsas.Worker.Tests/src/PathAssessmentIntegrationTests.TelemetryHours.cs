using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Telemetry.DeviceMetric;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Telemetry_hours_keep_independent_signed_reporters_until_redaction_and_remove_target_history()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var sensor = AdvertSigningKey.Generate();
        using var a = AdvertSigningKey.Generate();
        using var b = AdvertSigningKey.Generate();
        var at =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant()) - Duration.FromHours(5);
        async Task Deliver(AdvertSigningKey listener, int seconds, string hex, int delay = 0)
        {
            var sample = at + Duration.FromSeconds(seconds);
            var signed = AdvertCodec.CreateSigned(
                sensor,
                (uint)sample.ToUnixTimeSeconds(),
                Convert.FromHexString(hex)
            );
            var payload = AdvertCodec
                .Encode(signed)
                .Match(left: _ => throw new InvalidOperationException(), right: value => value);
            await ReceiveAndProcessAsync(
                database,
                listener,
                PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload)),
                sample.ToDateTimeOffset().AddSeconds(delay),
                token
            );
        }
        await Deliver(a, 1, "844100000f06ff");
        await Deliver(b, 2, "844100000f06ff");
        await Deliver(a, 3, "844100000f06ff");
        await using var db = database.CreateDbContext();
        var third = at + Duration.FromSeconds(3);
        var sensorKey = Convert.ToHexStringLower(sensor.PublicKey.AsSpan());
        foreach (
            var sample in await db
                .DeviceMeasurements.Where(m => m.SampledAt == third)
                .Select(m => m.Id)
                .ToArrayAsync(token)
        )
        {
            await AdminAsync(
                database,
                0,
                ["removeSample", sensorKey, sample.ToString(), "--confirm", sensorKey],
                token
            );
        }
        var id = await ReadNodeIdAsync(database, sensor, token);
        var key = Convert.ToHexStringLower(a.PublicKey.AsSpan());
        async Task<string> Preview(string target) =>
            (await AdminAsync(database, 0, ["delete", target], token)).Split("Preview = ")[1][..64];
        var stale = await Preview(key);
        var manager = new TelemetryCompactionManager(database, new("01:00:00"));
        var run = new ITelemetryCompactionManager.Run(at + Duration.FromHours(3), true);
        Assert.Equal(6, (await manager.MaintainAsync(new(id, run), token)).Pruned);
        Assert.Equal(1, await db.RemovedSensorAdverts.CountAsync(token));
        await Deliver(a, 3, "844100000f06ff", 30);
        Assert.False(await db.DeviceMeasurements.AnyAsync(token));
        await AdminAsync(database, 2, ["delete", key, "--confirm", stale], token);
        Assert.Equal(
            2,
            await db.TelemetryHours.Select(h => h.ReporterNodeId).Distinct().CountAsync(token)
        );
        var reads = new NodeTelemetryManager(database);
        var window = new INodeTelemetryManager.Selection(id, [new(at, run.Now)]);
        await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token);
        var excluded = await reads.ReadAsync(window, token);
        Assert.Equal(4, excluded.Length);
        Assert.All(excluded, s => Assert.Equal(1, s.Summary.SampleCount));
        await AdminAsync(database, 0, ["include", key, "--confirm", key], token);
        var restored = await reads.ReadAsync(window, token);
        Assert.Equal(6, restored.Length);
        Assert.All(
            restored.Where(s =>
                s.Source == INodeTelemetryManager.TelemetrySource.SignedSensorAdvert
            ),
            s => Assert.Equal(2, s.Summary.SampleCount)
        );
        Assert.Equal(
            8,
            restored
                .Where(s => s.Source == INodeTelemetryManager.TelemetrySource.DirectAdvert)
                .Sum(s => s.Summary.SampleCount)
        );
        // A new signed fragment behind the boundary cannot replace pruned history.
        await Deliver(a, 4, "844100000f06ff");
        var fragments = await db.DeviceMeasurements.Select(m => m.Id).ToArrayAsync(token);
        Assert.Equal(2, fragments.Length);
        for (var i = 0; i < fragments.Length; i++)
        {
            await AdminAsync(
                database,
                0,
                ["removeSample", sensorKey, fragments[i].ToString(), "--confirm", sensorKey],
                token
            );
            Assert.Equal(1 - i, await db.DeviceMeasurements.CountAsync(token));
            Assert.Equal(2, await db.RemovedSensorAdverts.CountAsync(token));
        }
        await Deliver(a, 4, "844100000f06ff", 30);
        Assert.False(await db.DeviceMeasurements.AnyAsync(token));
        Assert.Equal(4, await db.TelemetryHours.CountAsync(token));
        foreach (var identity in new[] { a, b, sensor })
        {
            var target = Convert.ToHexStringLower(identity.PublicKey.AsSpan());
            await AdminAsync(
                database,
                0,
                ["delete", target, "--confirm", await Preview(target)],
                token
            );
            if (identity == b)
            {
                Assert.Equal(
                    4,
                    await db.TelemetryHours.CountAsync(h => h.ReporterNodeId == null, token)
                );
                var series = await reads.ReadAsync(window, token);
                Assert.Equal(2, series.Length);
                Assert.All(series, s =>
                {
                    Assert.Equal(2, s.Summary.SampleCount);
                    Assert.Equal(Option<Guid>.None, s.Latest.ReporterNodeId);
                });
            }
        }
        Assert.False(await db.TelemetryHours.AnyAsync(token));
        Assert.False(await db.TelemetryBoundaries.AnyAsync(token));
        Assert.False(await db.RemovedSensorAdverts.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Telemetry_hours_serialize_cleanup_with_both_delivery_orders_per_target()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var device = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        var now = HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant());
        async Task Send(AdvertSigningKey who, int minute, params IInterceptor[] interceptors)
        {
            var key = Convert.ToHexStringLower(who.PublicKey.AsSpan());
            var timestamp = (
                now - Duration.FromHours(3) + Duration.FromMinutes(minute)
            ).ToDateTimeOffset();
            var data = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp,
                    stats = new { battery_mv = 3900 },
                }
            );
            await using var delivery = database.CreateDbContext(interceptors);
            var result = await new ObserverStatusManager(
                delivery,
                new FixedAssessmentClock(now)
            ).RecordStatusAsync(new([.. data], new("mqtt", "TST", key, timestamp)), token);
            Assert.True(result.Match(left: _ => false, right: _ => true));
        }
        await Send(device, 0);
        var node = await ReadNodeIdAsync(database, device, token);
        var pauseDelivery = new PauseContentSave();
        var write = Send(device, 1, pauseDelivery);
        await pauseDelivery.Entered.Task.WaitAsync(token);
        var pauseCleanup = new PauseContentSave();
        var manager = new TelemetryCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(pauseCleanup)),
            new("01:00:00")
        );
        var cleanup = manager.MaintainAsync(new(node, new(now, true)), token);
        pauseDelivery.Release.TrySetResult();
        await write;
        await pauseCleanup.Entered.Task.WaitAsync(token);
        var late = Send(device, 2);
        await Send(other, 0);
        Assert.False(late.IsCompleted);
        pauseCleanup.Release.TrySetResult();
        Assert.Equal(2, (await cleanup).Pruned);
        await late;
        await using var db = database.CreateDbContext();
        Assert.Equal(2, (await db.TelemetryHours.SingleAsync(token)).Count);
        Assert.False(
            (await db.DeviceMeasurements.SingleAsync(m => m.NodeId == node, token)).Compacted
        );
        var committed = new HourCommit(requireTelemetry: true);
        using var mqtt = CreateMaintenanceConsumer(database);
        using var job = new HourlyCompaction(
            new FixedAssessmentClock(now),
            new TrafficCompactionManager(database, new(), database.Policy),
            new PacketRetentionManager(database, new()),
            Deletions(database, now),
            new TelemetryCompactionManager(
                new ChannelReadTestFactory(() => database.CreateDbContext(committed)),
                new("01:00:00")
            ),
            new ObserverReportManager(database, new FixedAssessmentClock(now)),
            new ObserverReceptionManager(database, new FixedAssessmentClock(now), new()),
            RepeaterActivityDetector(database, new FixedAssessmentClock(now)),
            ForwardingDeclineDetector(database, new FixedAssessmentClock(now)),
            NewLinkDeclineDetector(database, new FixedAssessmentClock(now)),
            NewDistantLinkDetector(database, new FixedAssessmentClock(now)),
            NewNightGapDetector(database, new FixedAssessmentClock(now)),
            NewPropagationDetector(database, new FixedAssessmentClock(now)),
            new RoutingLoopManager(database, new FixedAssessmentClock(now), database.Policy),
            new ResolutionDeclineManager(database, new FixedAssessmentClock(now), database.Policy),
            new RouteChangeManager(database, new FixedAssessmentClock(now), database.Policy),
            mqtt,
            NullLogger<HourlyCompaction>.Instance
        );
        await job.StartAsync(token);
        await committed.Completed.Task.WaitAsync(token);
        await job.StopAsync(token);
        Assert.Equal(2, (await db.TelemetryHours.SingleAsync(h => h.NodeId == node, token)).Count);
        Assert.True(await db.TelemetryHours.AnyAsync(h => h.NodeId != node && h.Count == 1, token));
    }

    [PgmqFact]
    public async Task Telemetry_hours_rebuild_sparse_intervals_and_prune_only_after_commit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var device = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(device.PublicKey.AsSpan());
        var start =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant())
            - Duration.FromHours(12);
        Instant At(int minutes) => start + Duration.FromMinutes(minutes);
        async Task Deliver(int minute, object stats, int? arrival = null)
        {
            var report = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp = At(minute).ToDateTimeOffset(),
                    stats,
                }
            );
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. report],
                    $"meshcore/TST/{key}/status",
                    "ws://synthetic.invalid/mqtt",
                    At(arrival ?? minute).ToDateTimeOffset()
                ),
                token
            );
            await using var work = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, work)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        await Deliver(
            0,
            new
            {
                battery_mv = 3000,
                uptime_secs = 900,
                packets_sent = 10,
                charging = false,
                tx_air_secs = 5,
            }
        );
        await Deliver(60, new { battery_mv = 4000, charging = true });
        await Deliver(80, new { battery_mv = 5000 });
        await Deliver(120, new { packets_sent = 15, tx_air_secs = 7210 });
        await Deliver(125, new { packets_sent = 15, tx_air_secs = 7220 });
        await Deliver(180, new { packets_sent = 1 });
        var id = await ReadNodeIdAsync(database, device, token);
        await using var db = database.CreateDbContext();
        var retention = new HistoryRetention("02:00:00", "06:00:00");
        var manager = new TelemetryCompactionManager(database, retention);
        var run = new ITelemetryCompactionManager.Run(At(210), false);
        Assert.Equal(id, Assert.Single(await manager.PendingAsync(run, token)));
        var result = await manager.MaintainAsync(new(id, run), token);
        var hours = db.TelemetryHours.AsNoTracking();
        Assert.Equal(result.Summaries, await hours.CountAsync(token));
        var one = At(60);
        var two = At(120);
        var three = At(180);
        Assert.False(await hours.AnyAsync(h => h.Start == three, token));
        var sent = hours.Where(h => h.Metric == PacketsSent && h.Start == two);
        Assert.Equal(5, (await sent.SingleAsync(token)).Increment);
        Assert.Equal(7500, (await sent.SingleAsync(token)).CoveredSeconds);
        Assert.Equal(
            10,
            (
                await hours.SingleAsync(h => h.Metric == TransmitAirtime && h.Start == two, token)
            ).Increment
        );
        Assert.Equal(
            1,
            (await hours.SingleAsync(h => h.Metric == Charging && h.Start == one, token)).Changes
        );
        Assert.Equal(0, (await manager.MaintainAsync(new(id, run), token)).Summaries);
        await Deliver(70, new { battery_mv = 2000, uptime_secs = 0 }, 215);
        await Deliver(100, new { uptime_secs = 300 }, 216);
        var failed = new TelemetryCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(new RejectHour())),
            retention
        );
        var clean = new ITelemetryCompactionManager.Target(id, new(At(240), true));
        var before = await db.DeviceMeasurements.CountAsync(token);
        await Assert.ThrowsAsync<IOException>(() => failed.MaintainAsync(clean, token));
        Assert.Equal(before, await db.DeviceMeasurements.CountAsync(token));
        Assert.False(await db.TelemetryBoundaries.AnyAsync(token));
        Assert.Equal(5, (await sent.SingleAsync(token)).Increment);
        Assert.False(await db.EligibleTelemetryHours.AnyAsync(h => h.Start >= one, token));
        await manager.MaintainAsync(new(id, new(two, false)), token);
        Assert.False(await sent.AnyAsync(token));
        Assert.Contains(id, await manager.PendingAsync(run, token));
        var retry = await manager.MaintainAsync(clean, token);
        Assert.True(retry.Pruned > 0);
        Assert.Equal(At(120), (await db.TelemetryBoundaries.SingleAsync(token)).PrunedBefore);
        Assert.Equal(0, (await sent.SingleAsync(token)).Increment);
        Assert.Equal(300, (await sent.SingleAsync(token)).CoveredSeconds);
        Assert.Null(
            (
                await hours.SingleAsync(h => h.Start == three && h.Metric == PacketsSent, token)
            ).Increment
        );
        var voltage = await hours.SingleAsync(
            h => h.Start == one && h.Metric == BatteryVoltage,
            token
        );
        Assert.Equal(
            (2m, 5m, 11m, 3, 4m, 5m),
            (
                voltage.Minimum,
                voltage.Maximum,
                voltage.Sum,
                voltage.Count,
                voltage.First,
                voltage.Last
            )
        );
        Assert.Equal(
            1,
            (await hours.SingleAsync(h => h.Metric == Uptime && h.Start == one, token)).Resets
        );
        var reads = new NodeTelemetryManager(database);
        var window = new INodeTelemetryManager.Selection(id, [new(start, two), new(two, At(240))]);
        var series = await reads.ReadAsync(window, token);
        var gauges = series.Single(s => s.Metric == "BATTERY_VOLTAGE");
        Assert.Equal(4, gauges.Summary.SampleCount);
        Assert.Equal(Option.Some(3.5), gauges.Summary.Average);
        Assert.Equal(Option.Some(3.5), gauges.Buckets[0].Average);
        Assert.Equal(0, gauges.Buckets[1].SampleCount);
        var split = (
            await reads.ReadAsync(new(id, [new(one, At(75)), new(At(75), two)]), token)
        ).Single(s => s.Metric == "BATTERY_VOLTAGE");
        Assert.Equal(3, split.Summary.SampleCount);
        Assert.All(split.Buckets, b => Assert.Equal(0, b.SampleCount));
        var packets = series.Single(s => s.Metric == "PACKETS_SENT");
        Assert.Equal(Option.Some(0d), packets.Summary.Change);
        Assert.Equal(Option.Some(300d), packets.Summary.CoveredSeconds);
        Assert.Equal(Option.Some(1), series.Single(s => s.Metric == "UPTIME").Summary.Resets);
        Assert.Equal(
            Option.Some(1),
            series.Single(s => s.Metric == "CHARGING").Summary.StateChanges
        );
        var remove = await db.DeviceMeasurements.SingleAsync(
            m => m.Metric == PacketsSent && m.SampledAt == two,
            token
        );
        await AdminAsync(
            database,
            0,
            ["removeSample", key, remove.Id.ToString(), "--confirm", key],
            token
        );
        Assert.False(await sent.AnyAsync(token));
        await Deliver(120, new { packets_sent = 99 }, 250);
        await manager.MaintainAsync(clean, token);
        Assert.Equal(1, (await sent.SingleAsync(token)).Count);
        Assert.Null((await sent.SingleAsync(token)).CoveredSeconds);
        // A reboot before the first raw counter does not invalidate later increments.
        await Deliver(130, new { uptime_secs = 1 }, 256);
        await Deliver(140, new { packets_recv = 5 }, 257);
        await Deliver(150, new { uptime_secs = 12 }, 258);
        await Deliver(160, new { packets_recv = 8 }, 259);
        var afterReset = await reads.ReadAsync(new(id, [new(At(155), At(165))]), token);
        Assert.Equal(
            Option.Some(3d),
            afterReset.Single(s => s.Metric == "PACKETS_RECEIVED").Summary.Change
        );
        await Deliver(10, new { battery_mv = 4600 }, 260);
        var late = await manager.MaintainAsync(clean, token);
        Assert.Equal(1, late.Pending);
        Assert.Equal(
            Option.Some(3.5),
            (await reads.ReadAsync(window, token))
                .Single(s => s.Metric == "BATTERY_VOLTAGE")
                .Summary.Average
        );
        var expired = await manager.MaintainAsync(new(id, new(At(420), true)), token);
        Assert.True(expired.Expired > 0);
        Assert.False(await hours.AnyAsync(h => h.Start < one, token));
        Assert.True(await hours.AnyAsync(h => h.Start == one, token));
        Assert.Equal(1, await db.DeviceMeasurements.CountAsync(m => !m.Removed, token));
        Assert.True(
            await db.DeviceMeasurements.AnyAsync(
                m => m.Id == remove.Id && m.Removed && m.Value == 0,
                token
            )
        );
        await Deliver(120, new { packets_sent = 99 }, 450);
        Assert.Equal(1, (await manager.MaintainAsync(new(id, new(At(600), true)), token)).Pending);
        Assert.False(await hours.AnyAsync(token));
        Assert.Empty(await reads.ReadAsync(window, token));
    }
}
