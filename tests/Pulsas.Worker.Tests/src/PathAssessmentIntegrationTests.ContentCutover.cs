using System.Reflection;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;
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
        using var consumer = new DummyMqttConsumer(
            Options.Create(new DummyMqttOptions()),
            NullLogger<DummyMqttConsumer>.Instance,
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
        Assert.Equal(1L, await CountAsync(source, "pgmq.hidden_ingestion", token));
    }

    [PathPgmqTheory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task Rejected_advert_result_and_quarantine_roll_back_if_source_archival_fails(
        int maximumAttempts
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options.MaximumAttempts = maximumAttempts;
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var id = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, [0x11, 0, 0x42], id, DateTimeOffset.UtcNow, token);
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var archive = $"a_{database.Options.ContentQueue}";
        await using (
            var hide = source.CreateCommand($"ALTER TABLE pgmq.{archive} RENAME TO hidden_archive")
        )
        {
            await hide.ExecuteNonQueryAsync(token);
        }
        await using (var worker = database.CreateDbContext())
        {
            var attempt = CreateProcessor(database, worker)
                .ProcessNextAsync(database.Options.ContentQueue, token);
            if (maximumAttempts == 1)
            {
                var archiveError = await Assert.ThrowsAsync<NpgmqException>(() => attempt);
                Assert.Equal(
                    PostgresErrorCodes.UndefinedTable,
                    Assert.IsType<PostgresException>(archiveError.InnerException).SqlState
                );
            }
            else
            {
                Assert.True(await attempt);
            }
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
            await using var readCount = source.CreateCommand(
                $"SELECT read_ct FROM pgmq.q_{database.Options.ContentQueue}"
            );
            Assert.Equal(maximumAttempts == 1 ? 0 : 1, await readCount.ExecuteScalarAsync(token));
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
            Assert.Equal(AdvertSignatureStatus.Malformed, content.SignatureVerification.Status);
            Assert.NotNull(content.PayloadFacts);
            Assert.Empty(await verified.ReceptionPathAssessments.ToArrayAsync(token));
            Assert.Empty(await verified.NeighbourObservations.ToArrayAsync(token));
            Assert.Empty(await verified.MeshNodes.ToArrayAsync(token));
        }
        Assert.Equal(1L, await CountAsync(source, $"pgmq.{archive}", token));
        Assert.Equal(
            1L,
            await CountAsync(source, $"pgmq.q_{database.Options.QuarantineQueue}", token)
        );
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
        Assert.Equal(hasNode, await verified.MeshNodes.AnyAsync(token));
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
            Assert.Null(await verified.MeshNodes.Select(node => node.Name).SingleAsync(token));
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
        Assert.Equal(originalMessage, await LinkAsync(verified, repeatedOld));
        Assert.Equal(originalMessage, await LinkAsync(verified, nowMatched));
        Assert.Equal(originalMessage, await LinkAsync(verified, retried));
        Assert.Equal(originalMessage, await LinkAsync(verified, missed));
        Assert.Equal(originalMessage, await LinkAsync(verified, repeatMiss));
        Assert.Single(await verified.ChatMessages.ToArrayAsync(token));
        Assert.Equal(3, await verified.PacketContents.CountAsync(token));
        Assert.Equal(4, await verified.MeshPackets.CountAsync(token));

        var reader = new MeshChannelReadManager(database);
        Assert.Single(await reader.ReadPublicMessagesByIdAsync([originalMessage.Value], token));
        var page = new ReceptionPage(originalMessage.Value, 10, null, null, true);
        var evidence = (await reader.ReadReceptionsAsync([page], token))[page];
        Assert.Equal(
            new[] { retried, nowMatched, repeatedOld, repeatMiss, missed, old },
            evidence.Receptions.Select(row => row.Id)
        );
        Assert.Equal(6L, evidence.TotalCount.ToNullable());
        var exact = new MeshPacketPayloadReadManager(database);
        var packetIds = await verified.MeshPackets.Select(row => row.Id).ToArrayAsync(token);
        var exactPackets = await exact.ReadPacketsByIdAsync(packetIds, token);
        Assert.Equal(packetIds.Length, exactPackets.Length);
        Assert.All(exactPackets, row => Assert.Equal(originalMessage, row.PublicChatMessageId));
        await AssertReceptionLinkAsync(originalMessage);
        await ReconcileAsync(Configuration(2, publication: false));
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
        Assert.Equal(1, await verified.ChatMessages.CountAsync(token));

        async Task AssertReceptionLinkAsync(Guid? expected)
        {
            var receptions = await new ReceptionReadManager(database).ReadReceptionsByIdAsync(
                [missed, nowMatched],
                token
            );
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
                .Encode(new(123, "retained history", attempt), key)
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
