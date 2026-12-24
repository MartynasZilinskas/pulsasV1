using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Packets;
using NodaTime;
using Npgmq;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Mqtt_callback_acknowledges_only_after_real_postgres_enqueue()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var queue = $"q_{database.Options.IngestionQueue}";
        var logger = new DummyMqttTests.CaptureLogger<DummyMqttConsumer>();
        using var consumer = new DummyMqttConsumer(
            Options.Create(new DummyMqttOptions()),
            logger,
            new ReportReceiver(database, Options.Create(database.Options))
        );
        var callback = typeof(DummyMqttConsumer).GetMethod(
            "OnMessageReceivedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var message = new MqttApplicationMessageBuilder()
            .WithTopic("meshcore/TST/observer/packets")
            .WithPayload([1, 2, 3])
            .Build();
        MqttApplicationMessageReceivedEventArgs CreateArgs() =>
            new("test", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask);
        Task Handle(MqttApplicationMessageReceivedEventArgs args) =>
            (Task)callback.Invoke(consumer, [args, token])!;

        var success = CreateArgs();
        await Handle(success);
        Assert.True(success.AutoAcknowledge);
        Assert.Equal(1L, await CountAsync(source, $"pgmq.{queue}", token));
        await using (
            var hide = source.CreateCommand($"ALTER TABLE pgmq.{queue} RENAME TO hidden_ingestion")
        )
        {
            await hide.ExecuteNonQueryAsync(token);
        }
        var failure = CreateArgs();
        var enqueueError = await Assert.ThrowsAsync<NpgmqException>(() => Handle(failure));
        Assert.Equal(
            PostgresErrorCodes.UndefinedTable,
            Assert.IsType<PostgresException>(enqueueError.InnerException).SqlState
        );
        Assert.False(failure.AutoAcknowledge);
        Assert.Contains(
            "MQTT report enqueue failed; packet was not acknowledged (NpgmqException).",
            logger.Messages
        );
        Assert.DoesNotContain(logger.Messages, entry =>
            entry.Contains("does not exist", StringComparison.Ordinal)
        );
        Assert.Equal(1L, await CountAsync(source, "pgmq.hidden_ingestion", token));
    }

    [PathPgmqTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_finalization_rolls_back_the_claim_and_recomputes_work(
        bool rejectedAdvert
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options.MaximumAttempts = 1;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var id = Guid.CreateVersion7();
        byte[] raw = rejectedAdvert ? [0x11, 0, 0x42] : [0x15, 0, 0x42];
        await ReceiveAsync(database, observer, raw, id, DateTimeOffset.UtcNow, token);
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var queueName = database.Options.ContentQueue;
        var archive = $"a_{queueName}";
        var head = await ReadContentHeadAsync(source, queueName, token);
        if (rejectedAdvert)
        {
            await using var worker = database.CreateDbContext(new FailAdvertVerdictSave());
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                CreateProcessor(database, worker).ProcessNextAsync(queueName, token)
            );
            Assert.Equal(head, await ReadContentHeadAsync(source, queueName, token));
        }
        await using (
            var breakArchive = source.CreateCommand(
                $"ALTER TABLE pgmq.{archive} RENAME TO hidden_archive"
            )
        )
        {
            await breakArchive.ExecuteNonQueryAsync(token);
        }
        var queue = new NpgmqClient(source);
        foreach (var failAfterAssessment in new[] { !rejectedAdvert, false })
        {
            await using var worker = database.CreateDbContext();
            var processor = CreateProcessor(
                database,
                worker,
                failAfterAssessment: failAfterAssessment
            );
            var failure = await Assert.ThrowsAsync<NpgmqException>(() =>
                processor.ProcessNextAsync(queueName, token)
            );
            Assert.Equal(
                PostgresErrorCodes.UndefinedTable,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
            Assert.Equal(head, await ReadContentHeadAsync(source, queueName, token));
        }
        await using (var verified = database.CreateDbContext())
        {
            var content = await verified.PacketContents.SingleAsync(token);
            Assert.Null(content.PayloadFacts);
            Assert.Equal(AdvertSignatureStatus.NotChecked, content.SignatureVerification.Status);
            Assert.Equal(
                1L,
                await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
            );
            Assert.Equal(
                0L,
                await CountAsync(source, $"pgmq.q_{database.Options.QuarantineQueue}", token)
            );
            Assert.Equal(0L, await CountAsync(source, "pgmq.hidden_archive", token));
            Assert.Empty(await verified.ReceptionPathAssessments.ToArrayAsync(token));
        }
        await using (
            var restore = source.CreateCommand(
                $"ALTER TABLE pgmq.hidden_archive RENAME TO {archive}"
            )
        )
        {
            await restore.ExecuteNonQueryAsync(token);
        }
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
        await using (var verified = database.CreateDbContext())
        {
            var content = await verified.PacketContents.SingleAsync(token);
            Assert.Equal(
                rejectedAdvert ? AdvertSignatureStatus.Malformed : AdvertSignatureStatus.NotChecked,
                content.SignatureVerification.Status
            );
            Assert.NotNull(content.PayloadFacts);
            Assert.Equal(
                rejectedAdvert ? 0 : 1,
                await verified.ReceptionPathAssessments.CountAsync(token)
            );
            Assert.Empty(await verified.NeighbourObservations.ToArrayAsync(token));
            Assert.Equal(
                observer.PublicKey.ToArray(),
                (await verified.MeshNodes.SingleAsync(token)).PublicKey
            );
        }
        Assert.Equal(1L, await CountAsync(source, $"pgmq.{archive}", token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{queueName}", token));
        var quarantine = await queue.ReadAsync<QuarantinedReport>(
            database.Options.QuarantineQueue,
            0,
            token
        );
        if (rejectedAdvert)
        {
            Assert.NotNull(quarantine?.Message);
            Assert.StartsWith("MalformedAdvert:", quarantine.Message.Reason);
            Assert.Equal(1, quarantine.Message.Attempts);
        }
        else
        {
            Assert.Null(quarantine);
        }
    }

    private class FailAdvertVerdictSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) => throw new DbUpdateConcurrencyException();
    }

    [PgmqFact]
    public async Task Failed_content_handoff_rolls_back_ingestion_without_spending_an_attempt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var settings = database.Options;
        settings.MaximumAttempts = 1;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        await ReceiveAsync(
            database,
            observer,
            [0x15, 0, 0x42],
            Guid.CreateVersion7(),
            DateTimeOffset.UtcNow,
            token
        );
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var head = await ReadContentHeadAsync(source, settings.IngestionQueue, token);
        await using var hide = source.CreateCommand(
            $"ALTER TABLE pgmq.q_{settings.ContentQueue} RENAME TO hidden_content"
        );
        await hide.ExecuteNonQueryAsync(token);

        await using (var worker = database.CreateDbContext())
        {
            var failure = await Assert.ThrowsAsync<NpgmqException>(() =>
                CreateProcessor(database, worker).ProcessNextAsync(settings.IngestionQueue, token)
            );
            Assert.Equal(
                PostgresErrorCodes.UndefinedTable,
                Assert.IsType<PostgresException>(failure.InnerException).SqlState
            );
        }
        Assert.Equal(head, await ReadContentHeadAsync(source, settings.IngestionQueue, token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.a_{settings.IngestionQueue}", token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.QuarantineQueue}", token));
        await using var verified = database.CreateDbContext();
        Assert.False(await verified.MeshPacketReceptions.AnyAsync(token));
        Assert.False(await verified.PacketContents.AnyAsync(token));

        await using var restore = source.CreateCommand(
            $"ALTER TABLE pgmq.hidden_content RENAME TO q_{settings.ContentQueue}"
        );
        await restore.ExecuteNonQueryAsync(token);
        var recovered = CreateProcessor(database, verified);
        Assert.True(await recovered.ProcessNextAsync(settings.IngestionQueue, token));
        Assert.Equal(1L, await CountAsync(source, $"pgmq.q_{settings.ContentQueue}", token));
        Assert.True(await recovered.ProcessNextAsync(settings.ContentQueue, token));
        Assert.Single(await verified.ReceptionPathAssessments.ToArrayAsync(token));
        Assert.Equal(1L, await CountAsync(source, $"pgmq.a_{settings.IngestionQueue}", token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.QuarantineQueue}", token));
    }

    [PgmqFact]
    public async Task Repeated_write_contention_does_not_spend_the_processing_budget()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var settings = database.Options;
        settings.MaximumAttempts = 2;
        settings.RetryDelaySeconds = 30;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        await ReceiveAsync(
            database,
            observer,
            [0x15, 0, 0x42],
            Guid.CreateVersion7(),
            DateTimeOffset.UtcNow,
            token
        );
        await using (var capture = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, capture)
                    .ProcessNextAsync(settings.IngestionQueue, token)
            );
        }

        var queueName = settings.ContentQueue;
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var head = await ReadContentHeadAsync(source, queueName, token);
        var conflict = new FailAssessmentSave(new DbUpdateConcurrencyException());
        await using (var worker = database.CreateDbContext(conflict))
        {
            Assert.False(
                await CreateProcessor(database, worker).ProcessNextAsync(queueName, token)
            );
        }
        Assert.Equal(2, conflict.Attempts);

        await using (var verified = database.CreateDbContext())
        {
            Assert.Equal(head, await ReadContentHeadAsync(source, queueName, token));
            Assert.Null((await verified.PacketContents.SingleAsync(token)).PayloadFacts);
            Assert.Empty(await verified.ReceptionPathAssessments.ToArrayAsync(token));
            Assert.Equal(0L, await CountAsync(source, $"pgmq.a_{queueName}", token));
            Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.QuarantineQueue}", token));
        }

        var queue = new NpgmqClient(source);
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker, failAfterAssessment: true)
                    .ProcessNextAsync(queueName, token)
            );
        }
        Assert.Equal(
            (head.Id, head.Attempts + 1, true),
            await ReadContentHeadAsync(source, queueName, token)
        );
        await queue.SetVtAsync(queueName, head.Id, 0, token);
        await using var recovered = database.CreateDbContext();
        Assert.True(await CreateProcessor(database, recovered).ProcessNextAsync(queueName, token));
        Assert.Single(await recovered.ReceptionPathAssessments.ToArrayAsync(token));
        Assert.Equal(1L, await CountAsync(source, $"pgmq.a_{queueName}", token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{settings.QuarantineQueue}", token));
    }

    [PgmqFact]
    public async Task Concurrent_content_workers_share_one_advert_verdict_across_exact_frames()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var raw = SignedAdvert(advertiser, at);
        var frame = PacketCodec
            .Decode(raw)
            .Match(left: _ => throw new InvalidOperationException(), right: value => value);
        var variant = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Direct, PacketType.Advert, frame.Payload.AsSpan())
        );
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, raw, firstId, at, token);
        await ReceiveAsync(database, observer, variant, secondId, at.AddSeconds(1), token);
        await ReceiveAsync(database, observer, raw, Guid.CreateVersion7(), at, token);
        await using (var worker = database.CreateDbContext())
        {
            var processor = CreateProcessor(database, worker);
            for (var index = 0; index < 3; index++)
            {
                Assert.True(
                    await processor.ProcessNextAsync(database.Options.IngestionQueue, token)
                );
            }
        }
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        Assert.Equal(
            2L,
            await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
        );
        var interpreter = new CountingPayloadManager();
        await Task.WhenAll(ProcessAsync(), ProcessAsync());
        await ProcessAsync(); // The second concurrent reader may have skipped the locked head.

        await using var verified = database.CreateDbContext();
        var content = await verified.PacketContents.SingleAsync(token);
        Assert.Equal(AdvertSignatureStatus.Verified, content.SignatureVerification.Status);
        Assert.Equal(1, interpreter.NewResults);
        Assert.NotNull(content.SignatureVerification.CheckedAt);
        Assert.Equal(
            2,
            await verified.MeshPackets.CountAsync(row => row.ContentId == content.Id, token)
        );
        Assert.Equal(2, await verified.MeshPacketReceptions.CountAsync(token));
        Assert.Equal(2, await verified.ReceptionPathAssessments.CountAsync(token));
        Assert.Equal(
            2L,
            await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
        );

        async Task ProcessAsync()
        {
            await using var worker = database.CreateDbContext();
            await CreateProcessor(database, worker, payloads: interpreter)
                .ProcessNextAsync(database.Options.ContentQueue, token);
        }
    }

    private class CountingPayloadManager : IPacketPayloadManager
    {
        private readonly PacketPayloadManager inner = new(SystemClock.Instance);
        private int newResults;
        public int NewResults => newResults;

        public void Interpret(StoredPacketContent content, CancellationToken cancellationToken)
        {
            if (content.PayloadFacts is null)
            {
                Interlocked.Increment(ref newResults);
            }
            inner.Interpret(content, cancellationToken);
        }
    }

    [PathPgmqTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Out_of_order_content_writes_reread_the_winner_at_the_attempt_limit(
        bool groupText
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options.MaximumAttempts = 1;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();
        var channels = groupText
            ? ImmutableArray.Create(
                ConfiguredChannel.Create(
                    ChannelKind.ExplicitKey,
                    "race",
                    "race",
                    true,
                    new byte[16]
                )
            )
            : [];
        byte[] raw = [0x15, 1, 0x11, 0x42];
        if (groupText)
        {
            using var key = channels[0].CreateKey();
            var payload = Assert.IsType<byte[]>(
                GroupTextCodec
                    .Encode(new(123, "race"), key)
                    .Match<object>(left: error => error, right: bytes => bytes)
            );
            raw = PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, path: [0x11])
            );
        }
        await ReceiveAsync(database, observer, raw, firstId, at, token);
        await ReceiveAsync(database, observer, raw, secondId, at.AddTicks(1), token);
        await using (var capture = database.CreateDbContext())
        {
            var processor = CreateProcessor(database, capture);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            if (groupText)
            {
                (
                    await new ChannelCatalogueManager(
                        capture,
                        channels,
                        SystemClock.Instance
                    ).ReconcileChannelsAsync(token)
                ).Switch(left: error => Assert.Fail(error.ToString()), right: _ => { });
                // Pause on the chat-message link write, not the initial payload decode.
                var content = await capture.PacketContents.SingleAsync(token);
                new PacketPayloadManager(SystemClock.Instance).Interpret(content, token);
                await capture.SaveChangesAsync(token);
            }
        }

        // Model the two claims PGMQ can expose when same-group producers commit out of ID order.
        // Force the stale writer to reach its UPDATE only after the other transaction has committed.
        var queueName = database.Options.ContentQueue;
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        await using (
            var split = source.CreateCommand(
                $"""
                UPDATE pgmq.q_{queueName}
                SET headers = jsonb_build_object('x-pgmq-group', msg_id::text)
                """
            )
        )
        {
            Assert.Equal(2, await split.ExecuteNonQueryAsync(token));
        }
        var pause = new PausePendingContentSave();
        await using var first = database.CreateDbContext(pause);
        await using var second = database.CreateDbContext();
        var stale = ContentProcessor(first).ProcessNextAsync(queueName, token);
        try
        {
            await pause.Reached.Task.WaitAsync(token);
            Assert.True(await ContentProcessor(second).ProcessNextAsync(queueName, token));
        }
        finally
        {
            pause.Resume.TrySetResult();
        }
        Assert.True(await stale);

        await using var check = database.CreateDbContext();
        var stored = await check.PacketContents.SingleAsync(token);
        Assert.NotNull(stored.PayloadFacts);
        if (groupText)
        {
            var message = await check.ChatMessages.SingleAsync(token);
            Assert.Equal(message.Id, stored.ChatMessageId);
            Assert.Equal("race", message.Text);
        }
        Assert.Single(await check.PathSteps.ToArrayAsync(token));
        Assert.Single(await check.PathHops.ToArrayAsync(token));
        Assert.Equal(2, await check.ReceptionPathAssessments.CountAsync(token));
        Assert.Equal(0L, await CountAsync(source, $"pgmq.q_{queueName}", token));
        Assert.Equal(
            0L,
            await CountAsync(source, $"pgmq.q_{database.Options.QuarantineQueue}", token)
        );
        Assert.Equal(2L, await CountAsync(source, $"pgmq.a_{queueName}", token));

        ReportQueueProcessor ContentProcessor(TrackingDbContext db) =>
            CreateProcessor(
                database,
                db,
                chat: new GroupTextManager(db, channels, SystemClock.Instance)
            );
    }

    private class PausePendingContentSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Reached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData
                    .Context!.ChangeTracker.Entries<StoredPacketContent>()
                    .Any(entry => entry.State == EntityState.Modified) && Reached.TrySetResult()
            )
            {
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [PathPgmqTheory]
    [InlineData("valid", "VERIFIED", true)]
    [InlineData("nul-name", "VERIFIED", true)]
    [InlineData("invalid", "INVALID_SIGNATURE", false)]
    [InlineData("malformed", "MALFORMED", false)]
    [InlineData("unsupported", "NOT_CHECKED", false)]
    public async Task Gateway_reads_completed_advert_outcomes_without_inventing_trust(
        string kind,
        string signature,
        bool hasNode
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var raw = SignedAdvert(advertiser, at);
        switch (kind)
        {
            case "nul-name":
                var advert = AdvertCodec.CreateSigned(
                    advertiser,
                    (uint)at.ToUnixTimeSeconds(),
                    [0x82, 0x41, 0x00, 0x42]
                );
                var body = AdvertCodec
                    .Encode(advert)
                    .Match(
                        left: error => throw new InvalidOperationException(error.ToString()),
                        right: bytes => bytes
                    );
                raw = PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Flood, PacketType.Advert, body)
                );
                break;
            case "invalid":
                raw[^1] ^= 1;
                break;
            case "malformed":
                raw = [0x11, 0x00, 0x42];
                break;
            case "unsupported":
                raw[0] |= 0x40;
                break;
        }
        var id = await ReceiveAndProcessAsync(database, observer, raw, at, token);

        await using var verified = database.CreateDbContext();
        Assert.Equal(
            hasNode,
            await verified.MeshNodes.AnyAsync(
                n => n.PublicKey == advertiser.PublicKey.ToArray(),
                token
            )
        );
        Assert.Equal(hasNode, await verified.NeighbourObservations.AnyAsync(token));
        var rejected = kind is "invalid" or "malformed";
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        Assert.Equal(
            1L,
            await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
        );
        Assert.Equal(
            rejected ? 1L : 0L,
            await CountAsync(source, $"pgmq.q_{database.Options.QuarantineQueue}", token)
        );
        if (rejected)
        {
            Assert.False(await verified.ReceptionPathAssessments.AnyAsync(token));
        }
        if (kind == "nul-name")
        {
            var rejectedMetadata = await verified.MeshNodes.SingleAsync(
                n => n.PublicKey == advertiser.PublicKey.ToArray(),
                token
            );
            Assert.Null(rejectedMetadata.Name);
            Assert.Null(rejectedMetadata.AdvertMetadataTimestamp);
        }

        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string query = """
            query ($id: ID!) { meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
              packet { ... on MeshPacket { payload { ... on AdvertPayload { publicKey signatureStatus name } } } }
            } } }
            """;
        var result = await PostGraphqlQueryAsync(client, query, new { id }, token);
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var payload = result
            .GetProperty("data")
            .GetProperty("meshPacketReceptionById")
            .GetProperty("packet")
            .GetProperty("payload");
        Assert.Equal(signature, payload.GetProperty("signatureStatus").GetString());
        if (kind == "nul-name")
        {
            Assert.Equal("A\0B", payload.GetProperty("name").GetString());
        }
        if (kind is "malformed" or "unsupported")
        {
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("publicKey").ValueKind);
        }
    }

    [PgmqFact]
    public async Task New_handoff_reconsiders_miss_and_key_change_keeps_successful_history()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var oldConfig = Configuration(1);
        var newConfig = Configuration(2);
        var original = Encode(oldConfig, 0);
        var changed = Encode(newConfig, 0);
        var retry = Encode(newConfig, 1);
        Assert.NotEqual(changed, retry);

        await ReconcileAsync(oldConfig);
        var old = await DeliverAsync(oldConfig, original, 0, 0x11);
        var missed = await DeliverAsync(oldConfig, changed, 1, 0x11);
        await using var before = database.CreateDbContext();
        var originalMessage = await LinkAsync(before, old);
        Assert.NotNull(originalMessage);
        Assert.Null(await LinkAsync(before, missed));
        Assert.NotNull(
            await before
                .MeshPacketReceptions.Where(row => row.Id == missed)
                .Select(row => row.Packet!.Content.GroupTextNoMatchRevision)
                .SingleAsync(token)
        );
        var repeatMiss = await DeliverAsync(oldConfig, changed, 2, 0x11);
        Assert.Null(await LinkAsync(before, repeatMiss));

        await ReconcileAsync(newConfig);
        var repeatedOld = await DeliverAsync(newConfig, original, 3, 0x22);
        var nowMatched = await DeliverAsync(newConfig, changed, 4, 0x11);
        var retried = await DeliverAsync(newConfig, retry, 5, 0x11);
        await using var verified = database.CreateDbContext();
        var changedMessage = await LinkAsync(verified, nowMatched);
        var retryMessage = await LinkAsync(verified, retried);
        Assert.NotNull(changedMessage);
        Assert.NotNull(retryMessage);
        Assert.Equal(3, new[] { originalMessage, changedMessage, retryMessage }.Distinct().Count());
        Assert.Equal(originalMessage, await LinkAsync(verified, repeatedOld));
        Assert.Equal(changedMessage, await LinkAsync(verified, missed));
        Assert.Equal(changedMessage, await LinkAsync(verified, repeatMiss));
        Assert.Equal(3, await verified.ChatMessages.CountAsync(token));
        Assert.Equal(3, await verified.PacketContents.CountAsync(token));
        Assert.Equal(4, await verified.MeshPackets.CountAsync(token));

        var reader = new MeshChannelReadManager(database);
        Assert.Single(await reader.ReadPublicMessagesByIdAsync([originalMessage.Value], token));
        var page = new ReceptionPage(originalMessage.Value, 10, null, null, true);
        var evidence = (await reader.ReadReceptionsAsync([page], token))[page];
        Assert.Equal(new[] { repeatedOld, old }, evidence.Receptions.Select(row => row.Id));
        Assert.Equal(2L, evidence.TotalCount.ToNullable());
        var exact = new MeshPacketPayloadReadManager(database);
        var packetIds = await verified.MeshPackets.Select(row => row.Id).ToArrayAsync(token);
        var exactPackets = await exact.ReadPacketsByIdAsync(packetIds, token);
        Assert.Equal(packetIds.Length, exactPackets.Length);
        Assert.Equal(2, exactPackets.Count(row => row.PublicChatMessageId == originalMessage));
        Assert.Single(exactPackets, row => row.PublicChatMessageId == changedMessage);
        Assert.Single(exactPackets, row => row.PublicChatMessageId == retryMessage);
        await AssertReceptionLinkAsync(changedMessage);
        var textSearch = new ReceptionFilter([], [], [], null, null)
        {
            Search = new("good morning, kaunas!"),
        };
        var senderSearch = textSearch with { Search = new("živilė") };
        var packetReads = new ReceptionReadManager(database, database.Policy);
        Assert.NotEmpty(
            (await packetReads.ReadReceptionsAsync(textSearch, 2, null, false, null, token)).Rows
        );
        Assert.NotEmpty(
            (await packetReads.ReadReceptionsAsync(senderSearch, 2, null, false, null, token)).Rows
        );
        Assert.Single(
            (
                await packetReads.ReadReceptionsAsync(
                    textSearch with
                    {
                        Search = new("prie šilo"),
                    },
                    1,
                    null,
                    false,
                    null,
                    token
                )
            ).Rows
        );
        Assert.Empty(
            (
                await packetReads.ReadReceptionsAsync(
                    textSearch with
                    {
                        Search = new("prie silo"),
                    },
                    1,
                    null,
                    false,
                    null,
                    token
                )
            ).Rows
        );
        Assert.All(await verified.ChatMessages.AsNoTracking().ToArrayAsync(token), message =>
        {
            var display = message.Id == retryMessage ? "Zivile" : "Z\u030Civile\u0307";
            Assert.Equal(display, message.ClaimedSenderName);
            Assert.Equal("zivile", message.ClaimedSenderSearchName);
            Assert.Equal($"{display}: Good Morning, Kaunas! Prie Šilo.", message.Text);
        });
        foreach (var term in new[] { "živilė", "zivile", "Z\u030Civile\u0307" })
        {
            var matches = await packetReads.ReadReceptionsAsync(
                senderSearch with
                {
                    Search = new(term),
                },
                10,
                null,
                false,
                null,
                token
            );
            Assert.Equal(
                new[] { old, repeatedOld, missed, repeatMiss, nowMatched, retried }.Order(),
                matches.Rows.Select(row => row.Id).Order()
            );
        }
        var originalRow = verified.ChatMessages.Where(message => message.Id == originalMessage);
        await originalRow.ExecuteUpdateAsync(
            setters =>
                setters.SetProperty(message => message.ClaimedSenderSearchName, (string?)null),
            token
        );
        Assert.Equal(
            originalMessage,
            (await PacketSearchBackfill.FillSenderClaimsAsync(verified, null, 2, token)).Next
        );
        Assert.Equal(
            "zivile",
            await originalRow.Select(message => message.ClaimedSenderSearchName).SingleAsync(token)
        );
        Assert.Null(
            (await PacketSearchBackfill.FillSenderClaimsAsync(verified, null, 2, token)).Next
        );
        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        var publicPage = await FindSenderAsync();
        Assert.Single(publicPage.GetProperty("edges").EnumerateArray());
        Assert.True(publicPage.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var publicCursor = publicPage.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        await ReconcileAsync(Configuration(2, publication: false));
        AssertRevokedPage(await FindSenderAsync());
        AssertRevokedPage(await FindSenderAsync(publicCursor));
        await originalRow.ExecuteUpdateAsync(
            setters =>
                setters
                    .SetProperty(message => message.ClaimedSenderName, (string?)null)
                    .SetProperty(message => message.ClaimedSenderSearchName, (string?)null),
            token
        );
        Assert.Null(
            (await PacketSearchBackfill.FillSenderClaimsAsync(verified, null, 2, token)).Next
        );
        Assert.Empty(
            (await packetReads.ReadReceptionsAsync(textSearch, 2, null, false, null, token)).Rows
        );
        Assert.Empty(
            (await packetReads.ReadReceptionsAsync(senderSearch, 2, null, false, null, token)).Rows
        );
        Assert.Empty(await reader.ReadPublicMessagesByIdAsync([originalMessage.Value], token));
        await AssertReceptionLinkAsync(null);
        await using (var removed = database.CreateDbContext())
        {
            await new ChannelCatalogueManager(
                removed,
                [],
                SystemClock.Instance
            ).ReconcileChannelsAsync(token);
        }
        Assert.Empty(await reader.ReadPublicMessagesByIdAsync([originalMessage.Value], token));
        Assert.Equal(originalMessage, await LinkAsync(verified, old));
        await AssertReceptionLinkAsync(null);
        var afterRemoval = await DeliverAsync(null, Encode(newConfig, 2), 6, 0x11);
        Assert.Null(await LinkAsync(verified, afterRemoval));
        Assert.Equal(1, await verified.Channels.CountAsync(token));
        Assert.Equal(3, await verified.ChatMessages.CountAsync(token));

        async Task<JsonElement> FindSenderAsync(string? after = null)
        {
            const string query = """
                query ($after: Cursor) {
                  meshPacketReceptions(first: 1, after: $after, search: { term: "živilė" }) {
                    edges { node { id } } pageInfo { endCursor hasNextPage }
                  }
                }
                """;
            var result = await PostGraphqlQueryAsync(client, query, new { after }, token);
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty("meshPacketReceptions");
        }

        static void AssertRevokedPage(JsonElement page)
        {
            Assert.Empty(page.GetProperty("edges").EnumerateArray());
            Assert.False(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        }

        async Task AssertReceptionLinkAsync(Guid? expected)
        {
            var receptions = await new ReceptionReadManager(
                database,
                database.Policy
            ).ReadReceptionsByIdAsync([missed, nowMatched], token);
            Assert.Equal(2, receptions.Length);
            Assert.All(receptions, row =>
                Assert.Equal(expected, row.Details?.Packet?.PublicChatMessageId)
            );
        }

        static ConfiguredChannel Configuration(byte keyByte, bool publication = true) =>
            ConfiguredChannel.Create(
                ChannelKind.ExplicitKey,
                "cutover-test",
                "test-channel",
                publication,
                Enumerable.Repeat(keyByte, 16).ToArray()
            );

        static byte[] Encode(ConfiguredChannel configuration, byte attempt)
        {
            using var key = configuration.CreateKey();
            return GroupTextCodec
                .Encode(
                    new(
                        123,
                        $"{(attempt == 1 ? "Zivile" : "Z\u030Civile\u0307")}: Good Morning, Kaunas! Prie Šilo.",
                        attempt
                    ),
                    key
                )
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: bytes => bytes
                );
        }

        async Task ReconcileAsync(ConfiguredChannel configuration)
        {
            await using var worker = database.CreateDbContext();
            (
                await new ChannelCatalogueManager(
                    worker,
                    [configuration],
                    SystemClock.Instance
                ).ReconcileChannelsAsync(token)
            ).Switch(left: error => Assert.Fail(error.ToString()), right: _ => { });
        }

        async Task<Guid> DeliverAsync(
            ConfiguredChannel? configuration,
            byte[] payload,
            int second,
            byte hop
        )
        {
            var id = Guid.CreateVersion7();
            var raw = PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, path: [hop])
            );
            await ReceiveAsync(database, observer, raw, id, at.AddSeconds(second), token);
            await using var worker = database.CreateDbContext();
            var revision = ReferenceEquals(configuration, oldConfig) ? "before" : "after";
            var processor = CreateProcessor(
                database,
                worker,
                chat: new GroupTextManager(
                    worker,
                    configuration is null ? [] : [configuration],
                    SystemClock.Instance,
                    revision
                )
            );
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
            return id;
        }

        Task<Guid?> LinkAsync(TrackingDbContext db, Guid id) =>
            db
                .MeshPacketReceptions.Where(row => row.Id == id)
                .Select(row => row.Packet!.Content.ChatMessageId)
                .SingleAsync(token);
    }

    [PathPgmqTheory]
    [InlineData(PacketType.Ack, "12345678", "AckPayload", "checksumHex", "12345678")]
    [InlineData(PacketType.Text, "ABCD", "TextPayload", "destinationHash", "ab")]
    [InlineData((PacketType)12, "01", "Reserved12Payload", null, null)]
    [InlineData(PacketType.RawCustom, "01", "RawCustomPayload", null, null)]
    public async Task Exact_and_shared_reads_map_stored_shallow_and_opaque_facts(
        PacketType type,
        string body,
        string graphType,
        string? field,
        string? value
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var frame = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Direct, type, Convert.FromHexString(body))
        );
        await ReceiveAndProcessAsync(database, observer, frame, DateTimeOffset.UtcNow, token);
        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string query = """
            { meshPacketPayloads(first: 1) { edges { node {
              decodedPayload { ... on AckPayload { checksumHex } ... on TextPayload { destinationHash } __typename }
              firstPacket { payload { ... on AckPayload { checksumHex } ... on TextPayload { destinationHash } __typename } }
            } } } }
            """;
        var result = await PostGraphqlQueryAsync(client, query, new { }, token);
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var node = result
            .GetProperty("data")
            .GetProperty("meshPacketPayloads")
            .GetProperty("edges")[0]
            .GetProperty("node");
        foreach (
            var payload in new[]
            {
                node.GetProperty("decodedPayload"),
                node.GetProperty("firstPacket").GetProperty("payload"),
            }
        )
        {
            Assert.Equal(graphType, payload.GetProperty("__typename").GetString());
            if (field is not null)
            {
                Assert.Equal(value, payload.GetProperty(field).GetString());
            }
        }
    }
}
