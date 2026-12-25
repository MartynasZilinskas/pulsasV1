using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Telemetry;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Hourly_traffic_replaces_completed_hours_but_never_sums_distinct_counts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(2);
        var seed = at.AddMinutes(-1);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, seed), seed, token);
        var manager = new TrafficCompactionManager(database, new(), database.Policy);
        Task<Guid> Send(byte value, int minutes) =>
            ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.Flood,
                        PacketType.RawCustom,
                        [value],
                        value == 2 ? [] : relay.PublicKey.AsSpan(..2),
                        2
                    )
                ),
                at.AddMinutes(minutes),
                token
            );
        var first = await Send(1, 0);
        await Send(2, 1);
        await Send(3, 59);
        await Send(3, 60);
        await Send(4, 61);
        await Send(5, 65);
        await Send(6, 120);
        var hours = await manager.PendingAsync(new(now), token);
        Assert.Equal<Instant>(
            [start - Duration.FromHours(1), start, start + Duration.FromHours(1)],
            hours
        );
        foreach (var hour in hours)
        {
            Assert.Equal(Outcome.Completed, await manager.CompactAsync(new(hour, now), token));
        }
        Assert.Equal(Outcome.Open, await manager.CompactAsync(new(now, now), token));
        Assert.Empty(await manager.PendingAsync(new(now), token));
        await using var db = database.CreateDbContext();
        var summary = await new MeshTrafficReadManager(database).ReadSummaryAsync(
            new(new(start, now, [], [], []), true),
            token
        );
        Assert.Equal(5, summary.SharedPayloadCount);
        Assert.Equal(6, summary.ReceptionCount);
        var network = await db
            .TrafficHours.Where(h => h.Start >= start)
            .OrderBy(h => h.Start)
            .ToListAsync(token);
        Assert.Equal(2, network.Count);
        foreach (var hour in network)
        {
            var totals = JsonSerializer.Deserialize<JsonElement>(hour.Totals);
            Assert.Equal(3, totals.GetProperty("Payloads").GetInt32());
            Assert.Equal(3, totals.GetProperty("WirePackets").GetInt32());
            Assert.Equal(3, totals.GetProperty("Receptions").GetInt32());
            Assert.Equal(3, totals.GetProperty("Types").GetProperty("RawCustom").GetInt32());
            Assert.Equal(3, totals.GetProperty("Snr").GetProperty("Count").GetInt32());
            Assert.Equal(-75, totals.GetProperty("Rssi").GetProperty("Minimum").GetInt32());
            Assert.Equal(
                hour.Totals,
                await db
                    .ObserverTrafficHours.Where(o => o.Start == hour.Start)
                    .Select(o => o.Totals)
                    .SingleAsync(token)
            );
            var credit = await db.RelayTrafficHours.SingleAsync(h => h.Start == hour.Start, token);
            Assert.Equal(hour.Start == start ? 2 : 3, credit.NonAdvertPayloads);
            Assert.Equal(3, credit.NetworkNonAdvertPayloads);
            Assert.Equal(
                credit.HopPositions,
                totals.GetProperty("Quality")[0].GetProperty("Resolved").GetInt64()
            );
        }
        Assert.Equal(Outcome.Completed, await manager.CompactAsync(new(start, now), token));
        Assert.Equal(3, await db.TrafficHours.CountAsync(token));
        await Send(7, 45);
        Assert.Equal(start, Assert.Single(await manager.PendingAsync(new(now), token)));
        Assert.Equal(Outcome.Completed, await manager.CompactAsync(new(start, now), token));
        Assert.Equal(
            4,
            (
                await db.RelayTrafficHours.AsNoTracking().SingleAsync(h => h.Start == start, token)
            ).NetworkNonAdvertPayloads
        );
        Assert.True(
            await db.MeshPacketReceptions.AnyAsync(r => r.Id == first && r.TrafficCompacted, token)
        );
        var correction = db.MeshPacketReceptions.Where(r => r.Id == first);
        await using (var transaction = await db.Database.BeginTransactionAsync(token))
        {
            await TrafficCoverage.InvalidateAsync(correction, token);
            await correction.ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Signal.Rssi, -93),
                token
            );
            await transaction.CommitAsync(token);
        }
        Assert.False(await TrafficCoverage.Complete(db).AnyAsync(h => h.Start == start, token));
        var failed = new TrafficCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(new RejectHour())),
            new(),
            database.Policy
        );
        await Assert.ThrowsAsync<IOException>(() => failed.CompactAsync(new(start, now), token));
        Assert.False(await TrafficCoverage.Complete(db).AnyAsync(h => h.Start == start, token));
        Assert.Equal(3, await db.TrafficHours.CountAsync(token));
        var committed = new HourCommit();
        using var mqtt = CreateMaintenanceConsumer(database);
        using (
            var job = new HourlyCompaction(
                new FixedAssessmentClock(now),
                new TrafficCompactionManager(
                    new ChannelReadTestFactory(() => database.CreateDbContext(committed)),
                    new(),
                    database.Policy
                ),
                new PacketRetentionManager(database, new()),
                Deletions(database, now),
                new TelemetryCompactionManager(database, new()),
                new ObserverReportManager(database, new FixedAssessmentClock(now)),
                new ObserverReceptionManager(database, new FixedAssessmentClock(now), new()),
                RepeaterActivityDetector(database, new FixedAssessmentClock(now)),
                ForwardingDeclineDetector(database, new FixedAssessmentClock(now)),
                NewLinkDeclineDetector(database, new FixedAssessmentClock(now)),
                NewDistantLinkDetector(database, new FixedAssessmentClock(now)),
                NewNightGapDetector(database, new FixedAssessmentClock(now)),
                NewPropagationDetector(database, new FixedAssessmentClock(now)),
                new RoutingLoopManager(database, new FixedAssessmentClock(now), database.Policy),
                new ResolutionDeclineManager(
                    database,
                    new FixedAssessmentClock(now),
                    database.Policy
                ),
                new RouteChangeManager(database, new FixedAssessmentClock(now), database.Policy),
                mqtt,
                NullLogger<HourlyCompaction>.Instance
            )
        )
        {
            await job.StartAsync(token);
            await committed.Completed.Task.WaitAsync(token);
            await job.StopAsync(token);
        }
        Assert.True(await TrafficCoverage.Complete(db).AnyAsync(h => h.Start == start, token));
        var corrected = await db
            .TrafficHours.Where(h => h.Start == start)
            .Select(h => h.Totals)
            .SingleAsync(token);
        Assert.Equal(
            -93,
            JsonSerializer
                .Deserialize<JsonElement>(corrected)
                .GetProperty("Rssi")
                .GetProperty("Minimum")
                .GetInt32()
        );
        var shortHistory = new TrafficCompactionManager(
            database,
            new("00:20:00", "01:00:00"),
            database.Policy
        );
        Assert.Equal(2, await shortHistory.ExpireAsync(new(now), token));
        Assert.Equal(0, await shortHistory.ExpireAsync(new(now), token));
        Assert.Equal(1, await db.ObserverTrafficHours.CountAsync(token));
        Assert.Equal(1, await db.RelayTrafficHours.CountAsync(token));
        Assert.Equal(9, await db.MeshPacketReceptions.CountAsync(token));
    }

    [PgmqFact]
    public async Task Hourly_traffic_requires_processing_each_hearing_including_shared_rejections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var second = AdvertSigningKey.Generate();
        var at = Instant.FromUtc(2026, 11, 12, 10, 0);
        var input = new Hour(at, at + Duration.FromHours(1));
        var manager = new TrafficCompactionManager(database, new(), database.Policy);
        var advert = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.Advert, [0x42], [1, 2], 2)
        );
        await ReceiveAndProcessAsync(database, observer, advert, at.ToDateTimeOffset(), token);
        Assert.Equal(Outcome.Completed, await manager.CompactAsync(input, token));
        await using var db = database.CreateDbContext();
        foreach (
            var raw in new[]
            {
                advert,
                PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1], [1, 2], 2)
                ),
            }
        )
        {
            await ReceiveAsync(
                database,
                second,
                raw,
                Guid.CreateVersion7(),
                at.ToDateTimeOffset().AddMinutes(1),
                token
            );
            await using var worker = database.CreateDbContext();
            var processor = CreateProcessor(database, worker);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.Equal(Outcome.AwaitingProcessing, await manager.CompactAsync(input, token));
            Assert.False(await TrafficCoverage.Complete(db).AnyAsync(token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
            Assert.Equal(Outcome.Completed, await manager.CompactAsync(input, token));
            Assert.True(await TrafficCoverage.Complete(db).AnyAsync(token));
        }
        var totals = JsonSerializer.Deserialize<JsonElement>(
            (await db.TrafficHours.SingleAsync(token)).Totals
        );
        Assert.Equal(2, totals.GetProperty("Quality")[0].GetProperty("Rejected").GetInt32());
        Assert.Equal(3, totals.GetProperty("Receptions").GetInt32());
        Assert.Equal(2, totals.GetProperty("Payloads").GetInt32());
        Assert.Equal(2, await db.ObserverTrafficHours.CountAsync(token));
        await ResolvedHopProjection.RebuildAsync(db, token);
        Assert.False(await TrafficCoverage.Complete(db).AnyAsync(token));
        var late = new DuringHourSave(async cancellationToken =>
        {
            await ReceiveAsync(
                database,
                second,
                [0xff],
                Guid.CreateVersion7(),
                at.ToDateTimeOffset().AddMinutes(2),
                cancellationToken
            );
            await using var worker = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.IngestionQueue, cancellationToken)
            );
        });
        var concurrent = new TrafficCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(late)),
            new(),
            database.Policy
        );
        Assert.Equal(Outcome.Completed, await concurrent.CompactAsync(input, token));
        Assert.False(await TrafficCoverage.Complete(db).AnyAsync(token));
        Assert.Equal(Outcome.Completed, await manager.CompactAsync(input, token));
        var final = JsonSerializer.Deserialize<JsonElement>(
            await TrafficCoverage.Complete(db).Select(h => h.Totals).SingleAsync(token)
        );
        Assert.Equal(4, final.GetProperty("Receptions").GetInt32());
        Assert.Equal(2, final.GetProperty("Payloads").GetInt32());
        Assert.Equal(1, final.GetProperty("Types").GetProperty("Unlinked").GetInt32());
    }

    [Fact]
    public void History_retention_is_total_age_not_an_extension_after_detail()
    {
        var defaults = new HistoryRetention();
        Assert.Equal(Duration.FromDays(30), defaults.Detail);
        Assert.Equal(Duration.FromDays(730), defaults.Total);
        Assert.Throws<InvalidOperationException>(() => new HistoryRetention("00:00:00"));
        Assert.Throws<InvalidOperationException>(() =>
            new HistoryRetention("02:00:00", "01:00:00")
        );
        Assert.Throws<InvalidOperationException>(() => new HistoryRetention(total: "bad"));
    }

    private class HourCommit(bool requireTelemetry = false) : DbTransactionInterceptor
    {
        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (
                !requireTelemetry
                || eventData.Context?.ChangeTracker.Entries<TelemetryHour>().Any() == true
            )
            {
                Completed.TrySetResult();
            }
            return Task.CompletedTask;
        }
    }

    private class RejectHour : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) => throw new IOException("Simulated compaction failure after replacement");
    }

    private class DuringHourSave(Func<CancellationToken, Task> action) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            await action(cancellationToken);
            return result;
        }
    }
}
