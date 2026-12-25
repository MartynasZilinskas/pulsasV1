using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using Pulsas.Worker.ApiService.Configuration;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Packet_retention_resumes_after_a_committed_page_without_rebuilding_from_survivors()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(2);
        var retention = new HistoryRetention("01:00:00");
        await ReceiveAsync(
            database,
            observer,
            [0xff],
            Guid.CreateVersion7(),
            start.ToDateTimeOffset(),
            token
        );
        await using var db = database.CreateDbContext();
        Assert.True(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );
        var seed = await db.MeshPacketReceptions.AsNoTracking().SingleAsync(token);
        Assert.Null(seed.PacketId);
        db.MeshPacketReceptions.AddRange(
            Enumerable
                .Range(1, 104)
                .Select(i => new MeshPacketReception
                {
                    Id = Guid.CreateVersion7(),
                    ObserverId = seed.ObserverId,
                    BrokerId = seed.BrokerId,
                    RegionCode = seed.RegionCode,
                    ArrivedAt = start + Duration.FromSeconds(i),
                    DecodeError = seed.DecodeError,
                })
        );
        await db.SaveChangesAsync(token);
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        var input = new Hour(start, now);
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(input, token));
        var totals = await db.TrafficHours.Select(h => h.Totals).SingleAsync(token);
        var detail = db.ObserverTrafficHours.Select(h => h.QualityDetail);
        Assert.NotNull(await detail.SingleAsync(token));
        var failFirst = new DuringHourSave(_ => throw new IOException("first page"));
        var failed = new PacketRetentionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(failFirst)),
            retention
        );
        await Assert.ThrowsAsync<IOException>(() => failed.CleanAsync(new(now), token));
        Assert.False(await db.TrafficPruningHours.AnyAsync(token));
        Assert.NotNull(await detail.SingleAsync(token));
        var page = 0;
        var interrupted = new DuringHourSave(_ =>
            ++page == 2 ? throw new IOException("second page") : Task.CompletedTask
        );
        var cleanup = new PacketRetentionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(interrupted)),
            retention
        );
        await Assert.ThrowsAsync<IOException>(() => cleanup.CleanAsync(new(now), token));
        Assert.Equal(5, await db.MeshPacketReceptions.CountAsync(token));
        Assert.Null(await detail.SingleAsync(token));
        Assert.Equal(Outcome.AlreadyPruned, await traffic.CompactAsync(input, token));
        var retry = new PacketRetentionManager(database, retention);
        Assert.Equal(
            new IPacketRetentionManager.Result(5, 0),
            await retry.CleanAsync(new(now), token)
        );
        Assert.Equal(totals, await db.TrafficHours.Select(h => h.Totals).SingleAsync(token));
        Assert.False(await db.MeshPacketReceptions.AnyAsync(token));
    }

    [PathPgmqTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Packet_retention_does_not_sever_a_retained_legacy_candidates_support(
        bool sameHour
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(2);
        var at = start.ToDateTimeOffset();
        var retention = new HistoryRetention("01:00:00");
        var cleanup = new PacketRetentionManager(database, retention);
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    relay.PublicKey.AsSpan(..2),
                    2
                )
            ),
            sameHour ? at.AddMinutes(45) : at.AddHours(1),
            token
        );
        await using var db = database.CreateDbContext();
        var observation = await db.NeighbourObservations.SingleAsync(token);
        var blocked = sameHour ? 100 : 1;
        if (sameHour)
        {
            var seed = await db.MeshPacketReceptions.SingleAsync(
                r => r.Id == observation.SourceReceptionId,
                token
            );
            db.MeshPacketReceptions.AddRange(
                Enumerable
                    .Range(1, 99)
                    .Select(i => new MeshPacketReception
                    {
                        Id = Guid.CreateVersion7(),
                        ObserverId = seed.ObserverId,
                        BrokerId = seed.BrokerId,
                        RegionCode = seed.RegionCode,
                        ArrivedAt = start + Duration.FromSeconds(i),
                        DecodeError = "absent",
                    })
            );
        }
        var hop = await db.PathHops.SingleAsync(token);
        var candidate = Guid.CreateVersion7();
        db.PathStepCandidates.Add(
            new() { PathStepId = hop.PathStepId, MeshNodeId = observation.AdvertiserNodeId }
        );
        db.PathHopCandidates.Add(
            new()
            {
                Id = candidate,
                PathHopId = hop.Id,
                PathStepId = hop.PathStepId,
                MeshNodeId = observation.AdvertiserNodeId,
                Reasons = [PacketCandidateReason.NeighbourSupport],
            }
        );
        db.CandidateNeighbourSupports.Add(
            new()
            {
                Id = Guid.CreateVersion7(),
                CandidateId = candidate,
                NeighbourObservationId = observation.Id,
            }
        );
        await db.SaveChangesAsync(token);
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(new(start, now), token));
        if (!sameHour)
        {
            Assert.Equal(
                Outcome.Completed,
                await traffic.CompactAsync(new(start + Duration.FromHours(1), now), token)
            );
        }
        Assert.Equal(
            new IPacketRetentionManager.Result(0, blocked),
            await cleanup.CleanAsync(new(now - Duration.FromMinutes(30)), token)
        );
        Assert.Equal(1, await db.CandidateNeighbourSupports.CountAsync(token));
        var later = new IPacketRetentionManager.Run(now + Duration.FromHours(1));
        Assert.Equal(
            new IPacketRetentionManager.Result(1, blocked),
            await cleanup.CleanAsync(later, token)
        );
        Assert.Equal(
            new IPacketRetentionManager.Result(blocked, 0),
            await cleanup.CleanAsync(later, token)
        );
        Assert.False(await db.CandidateNeighbourSupports.AnyAsync(token));
        Assert.False(await db.PathSteps.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Packet_retention_preserves_chat_deduplication_measurements_and_shared_hearings()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var target = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(4);
        var at = start.ToDateTimeOffset();
        var retention = new HistoryRetention("01:00:00", "02:00:00");
        var cleanup = new PacketRetentionManager(database, retention);
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        var configuration = PacketConfiguration.Read(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?> { ["chat:hashtags:0"] = "#retained" }
                )
                .Build()
        );
        var channel = Assert.Single(configuration.Channels);
        await using var db = database.CreateDbContext();
        db.Channels.Add(
            new Channel
            {
                Id = Guid.CreateVersion7(),
                Name = channel.Name,
                Kind = channel.Kind,
                Active = true,
                Public = true,
            }
        );
        await db.SaveChangesAsync(token);
        using var key = channel.CreateKey();
        var payload = GroupTextCodec
            .Encode(new(100, "keep this message", 0), key)
            .Match(
                left: error => throw new InvalidOperationException(error.ToString()),
                right: value => value
            );
        var raw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, [1, 2], 2)
        );
        var first = await ReceiveAndProcessAsync(database, observer, raw, at, token);
        var content = await ReadContentIdAsync(database, first, token);
        await using (var project = database.CreateDbContext())
        await using (var tx = await project.Database.BeginTransactionAsync(token))
        {
            var result = await new GroupTextManager(
                project,
                configuration.Channels,
                SystemClock.Instance
            ).ProcessGroupTextAsync(new(first), token);
            result.Switch(left: error => Assert.Fail(error.ToString()), right: _ => { });
            await tx.CommitAsync(token);
        }
        var message = await db.ChatMessages.Select(m => m.Id).SingleAsync(token);
        var sensor = AdvertCodec.CreateSigned(
            target,
            (uint)at.ToUnixTimeSeconds(),
            Convert.FromHexString("844100000f06ff")
        );
        var encoded = AdvertCodec
            .Encode(sensor)
            .Match(
                left: error => throw new InvalidOperationException(error.ToString()),
                right: value => value
            );
        var sample = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.Advert, encoded)),
            at.AddSeconds(1),
            token
        );
        var measurementContent = await ReadContentIdAsync(database, sample, token);
        var advert = SignedAdvert(target, at.AddMinutes(1));
        await ReceiveAndProcessAsync(database, observer, advert, at.AddMinutes(1), token);
        var latest = await ReceiveAndProcessAsync(
            database,
            observer,
            advert,
            at.AddHours(3),
            token
        );
        Assert.Equal(
            new IPacketRetentionManager.Result(0, 3),
            await cleanup.CleanAsync(new(now), token)
        );
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(new(start, now), token));
        Assert.False(await db.TrafficHours.AnyAsync(token));
        Assert.Equal(
            new IPacketRetentionManager.Result(3, 0),
            await cleanup.CleanAsync(new(now), token)
        );
        Assert.Equal(
            latest,
            await db.NeighbourObservations.Select(o => o.SourceReceptionId).SingleAsync(token)
        );
        Assert.Equal(1, await db.MeshPackets.CountAsync(token));
        Assert.Equal(0, await db.PathSteps.CountAsync(token));
        Assert.Equal(
            2,
            await db.DeviceMeasurements.CountAsync(m => m.ContentId == measurementContent, token)
        );
        Assert.True(
            await db.PacketContents.AnyAsync(
                c => c.Id == measurementContent && c.RetentionDeferred,
                token
            )
        );
        Assert.True(
            await db.PacketContents.AnyAsync(
                c => c.Id == content && c.ChatMessageId == message,
                token
            )
        );
        var messages = new MeshChannelReadManager(database);
        Assert.Empty(await messages.ReadPublicMessagesByIdAsync([message], token));
        var replay = await ReceiveAndProcessAsync(database, observer, raw, at.AddHours(4), token);
        Assert.Equal(content, await ReadContentIdAsync(database, replay, token));
        Assert.Equal(message, await db.ChatMessages.Select(m => m.Id).SingleAsync(token));
        var restored = Assert.Single(await messages.ReadPublicMessagesByIdAsync([message], token));
        Assert.Equal("keep this message", restored.Text);
        Assert.Equal(1, restored.ReceptionCount);
    }

    [PathPgmqTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Packet_retention_racing_admission_retries_without_losing_the_new_observation(
        bool sameObserver
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var target = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(2);
        var at = start.ToDateTimeOffset();
        var retention = new HistoryRetention("01:00:00");
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        using var other = AdvertSigningKey.Generate();
        Assert.True(PacketCodec.TryDecode(SignedAdvert(target, at), out var frame));
        var advert = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.Advert,
                frame.Payload.AsSpan(),
                [1, 2],
                2
            )
        );
        var initial = await ReceiveAndProcessAsync(database, observer, advert, at, token);
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(new(start, now), token));
        Guid recent = default;
        var late = new DuringHourSave(async ct =>
            recent = await ReceiveAndProcessAsync(
                database,
                sameObserver ? observer : other,
                advert,
                now.ToDateTimeOffset(),
                ct
            )
        );
        var race = new PacketRetentionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(late)),
            retention
        );
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            race.CleanAsync(new(now), token)
        );
        Assert.Equal(
            Npgsql.PostgresErrorCodes.SerializationFailure,
            Assert.IsType<Npgsql.PostgresException>(error.GetBaseException()).SqlState
        );
        await using var db = database.CreateDbContext();
        Assert.True(
            await db.NeighbourObservations.AnyAsync(o => o.SourceReceptionId == initial, token)
        );
        Assert.Equal(2, await db.MeshPacketReceptions.CountAsync(token));
        var retry = new PacketRetentionManager(database, retention);
        Assert.Equal(
            new IPacketRetentionManager.Result(1, 0),
            await retry.CleanAsync(new(now), token)
        );
        Assert.Equal(
            recent,
            await db.NeighbourObservations.Select(o => o.SourceReceptionId).SingleAsync(token)
        );
        Assert.Equal(recent, await db.MeshPacketReceptions.Select(r => r.Id).SingleAsync(token));
        Assert.Equal(1, await db.PathHops.CountAsync(token));
        Assert.Equal(1, await db.PathSteps.CountAsync(token));
    }

    [PathPgmqTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Packet_retention_between_lookup_and_capture_does_not_spend_a_delivery_attempt(
        bool sameWire
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options.MaximumAttempts = 1;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(2);
        var retention = new HistoryRetention("01:00:00");
        var cleanup = new PacketRetentionManager(database, retention);
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        byte[] Wire(byte last) =>
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1], [1, last], 2)
            );
        await ReceiveAndProcessAsync(database, observer, Wire(2), start.ToDateTimeOffset(), token);
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(new(start, now), token));
        var id = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            Wire(sameWire ? (byte)2 : (byte)3),
            id,
            now.ToDateTimeOffset(),
            token
        );
        var calls = 0;
        var prune = new DuringHourSave(async ct =>
        {
            if (++calls == 1)
            {
                Assert.Equal(
                    new IPacketRetentionManager.Result(1, 0),
                    await cleanup.CleanAsync(new(now), ct)
                );
            }
        });
        await using var worker = database.CreateDbContext(prune);
        var processor = CreateProcessor(database, worker);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        await using var db = database.CreateDbContext();
        Assert.Equal(id, await db.MeshPacketReceptions.Select(r => r.Id).SingleAsync(token));
        Assert.Equal(
            id,
            await db.ReceptionPathAssessments.Select(a => a.ReceptionId).SingleAsync(token)
        );
        Assert.Equal(1, await db.MeshPackets.CountAsync(token));
        Assert.Equal(1, await db.PacketContents.CountAsync(token));
    }

    [PgmqFact]
    public async Task Packet_retention_requires_complete_hours_and_releases_only_replaced_adverts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var now = start + Duration.FromHours(2);
        var at = start.ToDateTimeOffset();
        var retention = new HistoryRetention("01:30:00");
        var cleanup = new PacketRetentionManager(database, retention);
        var traffic = new TrafficCompactionManager(database, retention, database.Policy);
        var advert = SignedAdvert(relay, at);
        var old = await ReceiveAndProcessAsync(database, observer, advert, at, token);
        var protectedId = await ReadPacketIdAsync(database, old, token);
        await ReceiveAndProcessAsync(database, observer, advert, at.AddMinutes(1), token);
        var prefix = relay.PublicKey.AsSpan(..2).ToArray();
        Task<Guid> Send(byte[] path, int minutes) =>
            ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1], path, 2)
                ),
                at.AddMinutes(minutes),
                token
            );
        var oldVariant = await Send([.. prefix, 0, 3], 2);
        var oldPacket = await ReadPacketIdAsync(database, oldVariant, token);
        await Send(prefix, 29);
        var boundary = await Send(prefix, 30);
        var content = await ReadContentIdAsync(database, boundary, token);
        var input = new Hour(start, now);
        var failed = new TrafficCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(new RejectHour())),
            retention,
            database.Policy
        );
        await Assert.ThrowsAsync<IOException>(() => failed.CompactAsync(input, token));
        Assert.Equal(
            new IPacketRetentionManager.Result(0, 4),
            await cleanup.CleanAsync(new(now), token)
        );
        Assert.Equal(Outcome.Completed, await traffic.CompactAsync(input, token));
        await using var db = database.CreateDbContext();
        var totals = await db.TrafficHours.Select(h => h.Totals).SingleAsync(token);
        var reject = new PacketRetentionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(new RejectHour())),
            retention
        );
        await Assert.ThrowsAsync<IOException>(() => reject.CleanAsync(new(now), token));
        Assert.Empty(await db.TrafficPruningHours.ToArrayAsync(token));
        Assert.Equal(5, await db.ReceptionPathAssessments.CountAsync(token));
        Assert.Equal(
            new IPacketRetentionManager.Result(4, 0),
            await cleanup.CleanAsync(new(now), token)
        );
        Assert.Equal(
            new IPacketRetentionManager.Result(0, 0),
            await cleanup.CleanAsync(new(now), token)
        );
        Assert.Equal(boundary, await db.MeshPacketReceptions.Select(r => r.Id).SingleAsync(token));
        Assert.Equal(
            boundary,
            await db.ReceptionPathAssessments.Select(r => r.ReceptionId).SingleAsync(token)
        );
        Assert.Equal(boundary, await db.ResolvedHops.Select(h => h.ReceptionId).SingleAsync(token));
        Assert.Equal(1, await db.PathHops.CountAsync(token));
        Assert.Equal(1, await db.PathSteps.CountAsync(token));
        Assert.False(await db.MeshPackets.AnyAsync(p => p.Id == oldPacket, token));
        Assert.True(await db.PacketContents.AnyAsync(c => c.Id == content, token));
        var key = relay.PublicKey.ToArray();
        var latest = db
            .MeshNodes.Where(n => n.PublicKey == key)
            .Select(n => n.LatestAdvertPacketId);
        Assert.Equal(protectedId, await latest.SingleAsync(token));
        Assert.True(
            await db.MeshPackets.AnyAsync(
                p => p.Id == protectedId && p.Content.VerifiedAdvertKey != null,
                token
            )
        );
        Assert.Empty(await db.NeighbourObservations.ToArrayAsync(token));
        Assert.Equal(Outcome.AlreadyPruned, await traffic.CompactAsync(input, token));
        var next = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(relay, at.AddHours(2)),
            at.AddHours(2),
            token
        );
        await cleanup.CleanAsync(new(now), token);
        Assert.False(await db.MeshPackets.AnyAsync(p => p.Id == protectedId, token));
        Assert.Equal(
            await ReadPacketIdAsync(database, next, token),
            await latest.SingleAsync(token)
        );
        Assert.Equal(2, await db.PacketContents.CountAsync(token));
        await Send(prefix, 20);
        Assert.Equal(Outcome.AlreadyPruned, await traffic.CompactAsync(input, token));
        Assert.Equal(
            new IPacketRetentionManager.Result(0, 2),
            await cleanup.CleanAsync(new(now + Duration.FromMinutes(1)), token)
        );
        Assert.False(await TrafficCoverage.Complete(db).AnyAsync(token));
        Assert.Equal(totals, await db.TrafficHours.Select(h => h.Totals).SingleAsync(token));
    }

    [PathPgmqTheory]
    [InlineData(null, 720)]
    [InlineData("02:00:00", 2)]
    public async Task Packet_history_cutoff_precedes_physical_cleanup(string? detail, int hours)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var cutoff = Instant.FromUtc(2026, 11, 12, 10, 0);
        var clock = new LifecycleClock { Now = cutoff + Duration.FromHours(hours) };
        var at = cutoff.ToDateTimeOffset();
        Task<Guid> Send(byte value, long offset) =>
            ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [value], [1, 2], 2)
                ),
                at.AddTicks(offset),
                token
            );
        var old = await Send(1, -10);
        var sibling = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [2], [3, 4], 2)
            ),
            at.AddTicks(-20),
            token
        );
        var hidden = await ReadPacketIdAsync(database, sibling, token);
        var boundary = await Send(2, 0);
        var recent = await Send(2, 10);
        var traffic = new TrafficCompactionManager(database, new(), database.Policy);
        foreach (var start in new[] { cutoff - Duration.FromHours(1), cutoff })
        {
            Assert.Equal(
                Outcome.Completed,
                await traffic.CompactAsync(new(start, clock.Now), token)
            );
        }
        await using var gateway = BuildLiveGateway(database, clock: clock, detail: detail);
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        async Task Check(int expected)
        {
            var result = await PostTrafficQueryAsync(
                client,
                """
                query ($from: Instant!, $to: Instant!) {
                  meshTrafficSummary(from: $from, to: $to) {
                    historyCoverage receptionCount wirePacketCount sharedPayloadCount
                  }
                }
                """,
                at.AddHours(-1),
                at.AddHours(1),
                null,
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            AssertTotals(
                result.GetProperty("data").GetProperty("meshTrafficSummary"),
                expected,
                1,
                1
            );
            var paths = gateway.Services.GetRequiredService<IPathEvidenceManager>();
            var quality = await paths.ReadQualityAsync(
                new(cutoff - Duration.FromHours(1), cutoff + Duration.FromHours(1), [], [], []),
                token
            );
            Assert.Equal(expected, Assert.Single(quality.Widths).Unknown);
            var reads = gateway.Services.GetRequiredService<IReceptionReadManager>();
            Guid[] ids = [old, boundary, recent];
            var available = await reads.ReadReceptionsByIdAsync(ids, token);
            Assert.Equal(expected, available.Length);
            Assert.DoesNotContain(available, r => r.Id == old);
            Assert.Equal(expected, (await reads.ReadPathAssessmentsAsync(ids, token)).Count);
            var payloads = gateway.Services.GetRequiredService<IMeshPacketPayloadReadManager>();
            Assert.Empty(
                await payloads.ReadPacketsByIdAsync(
                    [await ReadPacketIdAsync(database, old, token)],
                    token
                )
            );
            var group = Assert.Single(await payloads.ReadPayloadsAsync(10, null, token));
            Assert.Equal(1, group.PacketCount);
            Assert.Equal(expected, group.ReceptionCount);
            Assert.Empty(await payloads.ReadPacketsByIdAsync([hidden], token));
            Assert.Single(await payloads.ReadPacketsAsync([new(group.Id, 10, null)], token));
        }
        await Check(2);
        clock.Now += Duration.FromTicks(1);
        await Check(1);
        await gateway.StopAsync(token);
        await using var db = database.CreateDbContext();
        Assert.Equal(4, await db.MeshPacketReceptions.CountAsync(token));
    }
}
