using System.Collections.Concurrent;
using System.Text.Json;
using Funcky;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using Npgmq;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Ingestion;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Regions;
using Pulsas.TrafficGenerator;
using Pulsas.Worker.ApiService.Configuration;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IReportIngestionManager;
using static Pulsas.PacketProcessing.Contracts.Nodes.IAdvertNodeManager;

namespace Pulsas.Worker.Tests;

[Collection(nameof(GeographyDatabaseCollection))]
public partial class AdvertIntegrationTestsDelivery(GeographyDatabase geographyDatabase)
    : IAsyncLifetime
{
    private DeliveryDatabaseFactory Databases => new(geographyDatabase);

    private readonly ReportDeliveryOptions settings = new()
    {
        IngestionQueue = "test_in_" + Guid.NewGuid().ToString("N"),
        ContentQueue = "test_content_" + Guid.NewGuid().ToString("N"),
        QuarantineQueue = "test_failed_" + Guid.NewGuid().ToString("N"),
        MaximumAttempts = 2,
        RetryDelaySeconds = 0,
    };

    public async Task InitializeAsync()
    {
        await using var database = geographyDatabase.CreateDbContext();
        await database.Database.OpenConnectionAsync();
        var queue = new NpgmqClient((NpgsqlConnection)database.Database.GetDbConnection());
        foreach (
            var name in new[]
            {
                settings.IngestionQueue,
                settings.ContentQueue,
                settings.QuarantineQueue,
            }
        )
        {
            await queue.CreateQueueAsync(name);
        }
        await queue.CreateFifoIndexAsync(settings.ContentQueue);
    }

    public async Task DisposeAsync()
    {
        await using var database = geographyDatabase.CreateDbContext();
        await database.Database.OpenConnectionAsync();
        var queue = new NpgmqClient((NpgsqlConnection)database.Database.GetDbConnection());
        foreach (
            var name in new[]
            {
                settings.IngestionQueue,
                settings.ContentQueue,
                settings.QuarantineQueue,
            }
        )
        {
            await queue.DropQueueAsync(name);
        }
    }

    private class DeliveryDatabaseFactory(GeographyDatabase database)
        : IDbContextFactory<TrackingDbContext>
    {
        public TrackingDbContext CreateDbContext() => database.CreateDbContext();
    }

    private ReportScenario CreateScenario(int count, params AdvertSigningKey[] keys) =>
        new(Databases, count, keys);

    private class ReportScenario : IAsyncDisposable
    {
        private readonly DeliveryDatabaseFactory databases;
        private readonly AdvertSigningKey observerKey = AdvertSigningKey.Generate();
        private readonly List<byte[]> nodeKeys = [];
        public ObserverIdentity Observer { get; }
        public string Broker { get; } = $"ws://test-{Guid.NewGuid():N}.invalid/mqtt";
        public Guid[] Receptions { get; }

        public byte[] ObserverBytes => observerKey.PublicKey.ToArray();

        public ReportScenario(DeliveryDatabaseFactory databases, int count, AdvertSigningKey[] keys)
        {
            this.databases = databases;
            Observer = new(Convert.ToHexStringLower(observerKey.PublicKey.AsSpan()), "test");
            Receptions = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            nodeKeys.AddRange(keys.Select(key => key.PublicKey.ToArray()));
        }

        public Task ReceiveAsync(
            ReportDeliveryOptions options,
            ReadOnlyMemory<byte> report,
            DateTimeOffset arrivedAt,
            int index = 0,
            string? topic = null
        ) =>
            new ReportReceiver(databases, Options.Create(options)).ReceiveReportAsync(
                new(
                    Receptions[index],
                    [.. report.ToArray()],
                    topic ?? $"meshcore/KUN/{Observer.PublicKey}/packets",
                    Broker,
                    arrivedAt
                ),
                CancellationToken.None
            );

        public async ValueTask DisposeAsync()
        {
            try
            {
                await AdvertIntegrationTestsDelivery.CleanAsync(
                    databases,
                    Receptions,
                    Broker,
                    ObserverBytes,
                    nodeKeys
                );
            }
            finally
            {
                observerKey.Dispose();
            }
        }
    }

    [GeographyFact]
    public async Task Receiver_durably_accepts_original_report_without_inline_processing()
    {
        var databases = Databases;
        var receptionId = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        await new ReportReceiver(databases, Options.Create(settings)).ReceiveReportAsync(
            new(
                receptionId,
                [1, 2, 3],
                "meshcore/VNO/test/packets",
                "ws://synthetic.invalid/mqtt",
                at
            ),
            CancellationToken.None
        );
        // A fresh context/connection can observe the report after the receiver has gone away.
        await using var database = databases.CreateDbContext();
        await database.Database.OpenConnectionAsync();
        await using var command = database.Database.GetDbConnection().CreateCommand();
        command.CommandText =
            $"SELECT count(*) FROM pgmq.q_{settings.IngestionQueue} WHERE message ->> 'ReceptionId' = @id";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "id";
        parameter.Value = receptionId.ToString();
        command.Parameters.Add(parameter);
        Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        Assert.False(await database.MeshPacketReceptions.AnyAsync(row => row.Id == receptionId));
    }

    private ReportQueueProcessor Processor(
        TrackingDbContext database,
        IAdvertNodeManager? nodes = null,
        IReportIngestionManager? ingestion = null,
        PacketConfiguration? packetConfiguration = null,
        IGroupTextManager? groupText = null,
        ILogger<ReportQueueProcessor>? logger = null
    ) =>
        new(
            database,
            ingestion ?? new ReportIngestionManager(database, SystemClock.Instance),
            nodes ?? new AdvertNodeManager(database, SystemClock.Instance),
            groupText
                ?? new GroupTextManager(
                    database,
                    packetConfiguration?.Channels ?? [],
                    SystemClock.Instance
                ),
            Options.Create(settings),
            logger ?? NullLogger<ReportQueueProcessor>.Instance,
            new PathAssessmentManager(database, SystemClock.Instance, new()),
            new PacketPayloadManager(SystemClock.Instance),
            new ObserverStatusManager(database, SystemClock.Instance)
        );

    private async Task<bool> Process(
        string queue,
        Func<TrackingDbContext, IAdvertNodeManager>? nodes = null,
        Func<TrackingDbContext, IReportIngestionManager>? ingestion = null,
        PacketConfiguration? packetConfiguration = null,
        Func<TrackingDbContext, IGroupTextManager>? groupText = null,
        ILogger<ReportQueueProcessor>? logger = null
    )
    {
        await using var database = geographyDatabase.CreateDbContext();
        queue = queue == ReportQueues.Ingestion ? settings.IngestionQueue : settings.ContentQueue;
        return await Processor(
                database,
                nodes?.Invoke(database),
                ingestion?.Invoke(database),
                packetConfiguration,
                groupText?.Invoke(database),
                logger
            )
            .ProcessNextAsync(queue, CancellationToken.None);
    }

    private class FailingAfterWrite(IAdvertNodeManager inner) : IAdvertNodeManager
    {
        public Task<Either<ProcessAdvertError, Unit>> ProcessAdvertAsync(
            ProcessAdvertInput input,
            CancellationToken cancellationToken
        ) => inner.ProcessAdvertAsync(input, cancellationToken);

        public async Task<Either<ProcessAdvertError, Option<Guid>>> ProcessStoredAdvertAsync(
            Guid receptionId,
            CancellationToken cancellationToken
        )
        {
            await inner.ProcessStoredAdvertAsync(receptionId, cancellationToken);
            throw new InvalidOperationException("synthetic failure after node write");
        }
    }

    private class BlockingAfterWrite(
        IAdvertNodeManager inner,
        TaskCompletionSource entered,
        Task release
    ) : IAdvertNodeManager
    {
        public Task<Either<ProcessAdvertError, Unit>> ProcessAdvertAsync(
            ProcessAdvertInput input,
            CancellationToken cancellationToken
        ) => inner.ProcessAdvertAsync(input, cancellationToken);

        public async Task<Either<ProcessAdvertError, Option<Guid>>> ProcessStoredAdvertAsync(
            Guid receptionId,
            CancellationToken cancellationToken
        )
        {
            var result = await inner.ProcessStoredAdvertAsync(receptionId, cancellationToken);
            entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return result;
        }
    }

    private class ConcurrentIngestion(
        IReportIngestionManager inner,
        TaskCompletionSource ready,
        Action arrived
    ) : IReportIngestionManager
    {
        public async Task<Either<IngestReportError, IngestReportResult>> IngestReportAsync(
            IngestReportInput input,
            CancellationToken cancellationToken
        )
        {
            arrived();
            await ready.Task.WaitAsync(cancellationToken);
            return await inner.IngestReportAsync(input, cancellationToken);
        }
    }

    [GeographyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_reports_share_content_and_deduplicate_only_matching_receptions(
        bool duplicate
    )
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(2, key);
        var observer = scenario.Observer;
        var broker = scenario.Broker;
        var ids = scenario.Receptions;
        var at = DateTimeOffset.UtcNow;
        var raw = ObserverReports.CreateAdvert(key, 1, at);
        var logger = new ReceptionLogger();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (var index = 0; index < ids.Length; index++)
        {
            await scenario.ReceiveAsync(
                settings,
                ObserverReports.Packet(observer, raw, duplicate ? at : at.AddTicks(index)),
                at,
                index
            );
        }
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var first = geographyDatabase.CreateDbContext();
        await using var second = geographyDatabase.CreateDbContext();
        Task<bool> Attempt(TrackingDbContext database) =>
            Processor(
                    database,
                    ingestion: new ConcurrentIngestion(
                        new ReportIngestionManager(database, SystemClock.Instance),
                        ready,
                        () =>
                        {
                            if (Interlocked.Increment(ref count) == 2)
                            {
                                ready.TrySetResult();
                            }
                        }
                    ),
                    logger: logger
                )
                .ProcessNextAsync(settings.IngestionQueue, timeout.Token);
        Assert.All(await Task.WhenAll(Attempt(first), Attempt(second)), Assert.True);
        // A classified creation conflict remains queued for a fresh-context attempt.
        for (
            var retry = 0;
            retry < settings.MaximumAttempts
                && await Process(ReportQueues.Ingestion, logger: logger);
            retry++
        ) { }
        Assert.False(await Process(ReportQueues.Ingestion));
        await using var check = geographyDatabase.CreateDbContext();
        var rows = await check
            .MeshPacketReceptions.Where(row => ids.Contains(row.Id))
            .Include(row => row.Packet)
            .ToListAsync();
        Assert.Equal(duplicate ? 1 : 2, rows.Count);
        Assert.Single(rows.Select(row => row.PacketId).Distinct());
        Assert.Single(rows.Select(row => row.Packet!.ContentId).Distinct());
        Assert.Matches(
            "^[0-9A-HJKMNP-TV-Z]{10}$",
            Assert.Single(rows.Select(row => row.Packet!.DisplayAlias).Distinct())!
        );
        Assert.True(await Process(ReportQueues.Content));
        if (!duplicate)
        {
            Assert.True(await Process(ReportQueues.Content));
        }
        Assert.False(await Process(ReportQueues.Content));
        if (duplicate)
        {
            var entry = Assert.Single(logger.Duplicates);
            Assert.Equal(rows[0].Id, entry["ReceptionId"]);
            Assert.Equal(observer.PublicKey, entry["Observer"]);
            Assert.Equal(broker, entry["Broker"]);
            Assert.Equal(at, entry["ArrivedAt"]);

            // Neither broker, region nor delivery arrival participates in reception identity.
            var incomingBroker = $"ws://duplicate-{Guid.NewGuid():N}.invalid/mqtt";
            await new ReportReceiver(Databases, Options.Create(settings)).ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. ObserverReports.Packet(observer, raw, at)],
                    $"meshcore/PLQ/{observer.PublicKey}/packets",
                    incomingBroker,
                    at.AddSeconds(1)
                ),
                timeout.Token
            );
            Assert.True(await Process(ReportQueues.Ingestion, logger: logger));
            Assert.False(await Process(ReportQueues.Content));
            Assert.Equal(2, logger.Duplicates.Count);
            var repeated = logger.Duplicates.Last();
            Assert.Equal(rows[0].Id, repeated["ReceptionId"]);
            Assert.Equal(incomingBroker, repeated["Broker"]);
            Assert.Equal(at.AddSeconds(1), repeated["ArrivedAt"]);
            Assert.False(await check.Brokers.AnyAsync(item => item.Endpoint == incomingBroker));
        }
        var queue = await QueueAsync(check);
        Assert.Empty(await queue.ReadBatchAsync<string>(settings.QuarantineQueue));
    }

    private class ReceptionLogger : ILogger<ReportQueueProcessor>
    {
        public ConcurrentQueue<Dictionary<string, object?>> Duplicates { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (
                logLevel == LogLevel.Information
                && state is IEnumerable<KeyValuePair<string, object?>> fields
            )
            {
                Duplicates.Enqueue(fields.ToDictionary());
            }
        }
    }

    private class ReceptionCreationRace : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int writers;
        public ConcurrentQueue<string?> Constraints { get; } = new();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref writers) == 2)
            {
                ready.TrySetResult();
            }
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }

        public override Task SaveChangesFailedAsync(
            DbContextErrorEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (eventData.Exception.InnerException is PostgresException postgres)
            {
                Constraints.Enqueue(postgres.ConstraintName);
            }
            return Task.CompletedTask;
        }
    }

    [GeographyFact]
    public async Task Existing_packet_reception_identity_race_retries_without_duplicate_content_work()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(3, key);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var at = DateTimeOffset.UtcNow;
        var raw = ObserverReports.CreateAdvert(key, 1, at);
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(scenario.Observer, raw, at.AddTicks(-1)),
            at
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.True(await Process(ReportQueues.Content));
        for (var index = 1; index < 3; index++)
        {
            await scenario.ReceiveAsync(
                settings,
                ObserverReports.Packet(scenario.Observer, raw, at),
                at,
                index
            );
        }
        var race = new ReceptionCreationRace();
        var logger = new ReceptionLogger();
        await using var first = geographyDatabase.CreateDbContext(race);
        await using var second = geographyDatabase.CreateDbContext(race);
        Assert.All(
            await Task.WhenAll(
                Processor(first, logger: logger)
                    .ProcessNextAsync(settings.IngestionQueue, timeout.Token),
                Processor(second, logger: logger)
                    .ProcessNextAsync(settings.IngestionQueue, timeout.Token)
            ),
            Assert.True
        );
        Assert.Equal("ux_receptions_identity", Assert.Single(race.Constraints));
        // The losing claim rereads the winner and archives its duplicate before returning.
        Assert.False(await Process(ReportQueues.Ingestion, logger: logger));
        await using var check = geographyDatabase.CreateDbContext();
        Assert.Equal(
            2,
            await check.MeshPacketReceptions.CountAsync(row => scenario.Receptions.Contains(row.Id))
        );
        Assert.Single(logger.Duplicates);
        Assert.True(await Process(ReportQueues.Content));
        Assert.False(await Process(ReportQueues.Content));
        var queue = await QueueAsync(check);
        Assert.Empty(await queue.ReadBatchAsync<string>(settings.QuarantineQueue));
    }

    [GeographyFact]
    public async Task Queue_accepts_operator_defined_region_identifier()
    {
        var code = $"žemaitija-north_{Guid.NewGuid():N}";
        await using var database = geographyDatabase.CreateDbContext();
        database.Regions.Add(
            new StoredRegion
            {
                Id = Guid.NewGuid(),
                Code = code,
                CountryCode = "LT",
            }
        );
        await database.SaveChangesAsync();
        try
        {
            await using var scenario = CreateScenario(1);
            var at = DateTimeOffset.UtcNow;
            await scenario.ReceiveAsync(
                settings,
                ObserverReports.Packet(scenario.Observer, "050001", at),
                at,
                topic: $"meshcore/{code}/{scenario.Observer.PublicKey}/packets"
            );
            Assert.True(await Process(ReportQueues.Ingestion));
            var reception = await database.MeshPacketReceptions.SingleAsync(row =>
                row.Id == scenario.Receptions[0]
            );
            Assert.Equal(code, reception.RegionCode);
            Assert.NotNull(reception.ReceptionIdentity);
            Assert.Null(reception.HeardAt);
            Assert.True(await Process(ReportQueues.Content));
        }
        finally
        {
            await database.Regions.Where(row => row.Code == code).ExecuteDeleteAsync();
        }
    }

    [GeographyFact]
    public async Task Grouped_content_blocks_same_content_but_allows_other_content_to_commit()
    {
        using var key = AdvertSigningKey.Generate();
        using var otherKey = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(3, key, otherKey);
        var observer = scenario.Observer;
        var ids = scenario.Receptions;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? blocked = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var at = DateTimeOffset.UtcNow;
            for (var index = 0; index < ids.Length; index++)
            {
                var raw = ObserverReports.CreateAdvert(index < 2 ? key : otherKey, 1, at);
                await scenario.ReceiveAsync(
                    settings,
                    ObserverReports.Packet(observer, raw, at.AddTicks(index)),
                    at,
                    index
                );
                Assert.True(await Process(ReportQueues.Ingestion));
            }
            await using var database = geographyDatabase.CreateDbContext();
            blocked = Processor(
                    database,
                    new BlockingAfterWrite(
                        new AdvertNodeManager(database, SystemClock.Instance),
                        entered,
                        release.Task
                    )
                )
                .ProcessNextAsync(settings.ContentQueue, timeout.Token);
            await entered.Task.WaitAsync(timeout.Token);
            Assert.True(await Process(ReportQueues.Content));
            await using (var check = geographyDatabase.CreateDbContext())
            {
                Assert.True(
                    await check.MeshNodes.AnyAsync(node =>
                        node.PublicKey == otherKey.PublicKey.ToArray()
                    )
                );
                Assert.False(
                    await check.MeshNodes.AnyAsync(node =>
                        node.PublicKey == key.PublicKey.ToArray()
                    )
                );
            }
            Assert.False(await Process(ReportQueues.Content));
            release.SetResult();
            Assert.True(await blocked);
            Assert.True(await Process(ReportQueues.Content));
            Assert.False(await Process(ReportQueues.Content));
        }
        finally
        {
            release.TrySetResult();
            if (blocked is not null)
            {
                await blocked;
            }
        }
    }

    [GeographyFact]
    public async Task Host_shutdown_rolls_back_in_flight_content_and_claim_then_can_resume()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(1, key);
        var observer = scenario.Observer;
        var at = DateTimeOffset.UtcNow;
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(observer, ObserverReports.CreateAdvert(key, 1, at), at),
            at
        );
        Assert.True(await Process(ReportQueues.Ingestion));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(Options.Create(settings with { ContentConcurrency = 1 }));
        builder.Services.AddScoped(_ => geographyDatabase.CreateDbContext());
        builder.Services.AddScoped<IReportQueueProcessor>(provider =>
        {
            var database = provider.GetRequiredService<TrackingDbContext>();
            return Processor(
                database,
                new BlockingAfterWrite(
                    new AdvertNodeManager(database, SystemClock.Instance),
                    entered,
                    release.Task
                )
            );
        });
        builder.Services.AddHostedService<ReportQueueConsumer>();
        using var host = builder.Build();
        var consumer = Assert.IsType<ReportQueueConsumer>(
            Assert.Single(host.Services.GetServices<IHostedService>())
        );
        await host.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await host.StopAsync(shutdown.Token);
        }
        Assert.True(consumer.ExecuteTask!.IsCompletedSuccessfully);

        await using var check = geographyDatabase.CreateDbContext();
        Assert.False(
            await check.MeshNodes.AnyAsync(node => node.PublicKey == key.PublicKey.ToArray())
        );
        await check.Database.OpenConnectionAsync();
        await using var command = check.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT read_ct FROM pgmq.q_{settings.ContentQueue}";
        Assert.Equal(0, Assert.IsType<int>(await command.ExecuteScalarAsync()));
        var queue = new NpgmqClient((NpgsqlConnection)check.Database.GetDbConnection());
        Assert.Empty(await queue.ReadBatchAsync<QuarantinedReport>(settings.QuarantineQueue));
        Assert.True(await Process(ReportQueues.Content));
        Assert.True(
            await check.MeshNodes.AnyAsync(node => node.PublicKey == key.PublicKey.ToArray())
        );
    }

    private class FailingIngestionAfterWrite(IReportIngestionManager inner)
        : IReportIngestionManager
    {
        public async Task<Either<IngestReportError, IngestReportResult>> IngestReportAsync(
            IngestReportInput input,
            CancellationToken cancellationToken
        )
        {
            var result = await inner.IngestReportAsync(input, cancellationToken);
            if (result.Match(left: _ => false, right: _ => true))
            {
                throw new InvalidOperationException("synthetic failure after ingestion writes");
            }
            return result;
        }
    }

    private static async Task<NpgmqClient> QueueAsync(TrackingDbContext database)
    {
        await database.Database.OpenConnectionAsync();
        return new NpgmqClient((NpgsqlConnection)database.Database.GetDbConnection());
    }

    [GeographyTheory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public async Task Invalid_queue_envelopes_are_audited_without_blocking_following_work(
        string envelope
    )
    {
        await using var database = geographyDatabase.CreateDbContext();
        var queue = await QueueAsync(database);
        var id = await queue.SendAsync(settings.IngestionQueue, envelope);
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.False(await Process(ReportQueues.Ingestion));
        var quarantined = await queue.ReadAsync<QuarantinedReport>(settings.QuarantineQueue);
        Assert.NotNull(quarantined);
        Assert.Equal(id, quarantined.Message!.MessageId);
        Assert.Equal(1, quarantined.Message.Attempts);
        Assert.Equal("InvalidQueueEnvelope", quarantined.Message.Reason);
        Assert.Equal(envelope, quarantined.Message.OriginalEnvelope);
    }

    [GeographyTheory]
    [InlineData("MalformedJson")]
    [InlineData("ExpectedObject")]
    public async Task Malformed_reports_are_quarantined_without_fabricating_receptions(
        string reason
    )
    {
        await using var scenario = CreateScenario(1);
        var report = reason == "MalformedJson" ? "{"u8.ToArray() : "[]"u8.ToArray();
        await scenario.ReceiveAsync(settings, report, DateTimeOffset.UtcNow);
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.False(await Process(ReportQueues.Ingestion));
        await using var database = geographyDatabase.CreateDbContext();
        Assert.False(
            await database.MeshPacketReceptions.AnyAsync(row => row.Id == scenario.Receptions[0])
        );
        var queue = await QueueAsync(database);
        var quarantine = Assert.Single(
            await queue.ReadBatchAsync<QuarantinedReport>(settings.QuarantineQueue)
        );
        Assert.Contains(reason, quarantine.Message!.Reason);
    }

    [GeographyTheory]
    [InlineData("meshcore/invalid/invalid/packets", "InvalidTopic")]
    [InlineData("meshcore/KUN/invalid/packets", "InvalidTopic")]
    public async Task Invalid_topics_are_quarantined_before_following_valid_report(
        string topic,
        string expectedReason
    )
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(2, key);
        var at = DateTimeOffset.UtcNow;
        at = at.AddTicks(-(at.Ticks % 10)); // PostgreSQL timestamps retain microseconds.
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(scenario.Observer, "", at),
            at,
            topic: topic
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(
                scenario.Observer,
                ObserverReports.CreateAdvert(key, 1, at),
                at.AddMinutes(-10)
            ),
            at,
            index: 1
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.True(await Process(ReportQueues.Content));
        Assert.False(await Process(ReportQueues.Ingestion));
        Assert.False(await Process(ReportQueues.Content));
        await using var database = geographyDatabase.CreateDbContext();
        Assert.False(
            await database.MeshPacketReceptions.AnyAsync(row => row.Id == scenario.Receptions[0])
        );
        var accepted = await database.MeshPacketReceptions.SingleAsync(row =>
            row.Id == scenario.Receptions[1]
        );
        Assert.Equal(Instant.FromDateTimeOffset(at), accepted.ArrivedAt);
        Assert.Equal(
            "synthetic-1",
            (
                await database.MeshNodes.SingleAsync(node =>
                    node.PublicKey == key.PublicKey.ToArray()
                )
            ).Name
        );
        var queue = await QueueAsync(database);
        var quarantine = Assert.Single(
            await queue.ReadBatchAsync<QuarantinedReport>(settings.QuarantineQueue)
        );
        Assert.Contains(expectedReason, quarantine.Message!.Reason);
    }

    [GeographyFact]
    public async Task Retry_attempts_survive_rollback_and_exhaustion_quarantines_original_work()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(1, key);
        var observer = scenario.Observer;
        var broker = scenario.Broker;
        var reception = scenario.Receptions[0];
        var at = DateTimeOffset.UtcNow;
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(observer, ObserverReports.CreateAdvert(key, 1, at), at),
            at
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        for (var attempt = 1; attempt <= settings.MaximumAttempts; attempt++)
        {
            Assert.True(
                await Process(ReportQueues.Content, database => new FailingAfterWrite(
                    new AdvertNodeManager(database, SystemClock.Instance)
                ))
            );
            await using var check = geographyDatabase.CreateDbContext();
            Assert.False(
                await check.MeshNodes.AnyAsync(node => node.PublicKey == key.PublicKey.ToArray())
            );
        }
        Assert.False(await Process(ReportQueues.Content));
        await using var database = geographyDatabase.CreateDbContext();
        var queue = await QueueAsync(database);
        var quarantine = Assert.Single(
            await queue.ReadBatchAsync<QuarantinedReport>(settings.QuarantineQueue)
        );
        Assert.Equal(2, quarantine.Message!.Attempts);
        Assert.Equal("InvalidOperationException", quarantine.Message.Reason);
        Assert.Equal(
            reception,
            JsonSerializer
                .Deserialize<ContentWork>(quarantine.Message.OriginalEnvelope)!
                .ReceptionId
        );
    }

    [GeographyTheory]
    [InlineData("", "absent", false)]
    [InlineData("not-hex", "invalid_hex", false)]
    [InlineData("01", "malformed:", true)]
    public async Task Undecodable_packets_preserve_reception_evidence(
        string raw,
        string reason,
        bool hasRaw
    )
    {
        await using var scenario = CreateScenario(2);
        var observer = scenario.Observer;
        var broker = scenario.Broker;
        var reception = scenario.Receptions[0];
        var at = DateTimeOffset.UtcNow;
        await scenario.ReceiveAsync(settings, ObserverReports.Packet(observer, raw, at), at);
        Assert.True(await Process(ReportQueues.Ingestion));
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(observer, raw, at),
            at.AddSeconds(1),
            1
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        await using var database = geographyDatabase.CreateDbContext();
        var stored = await database.MeshPacketReceptions.SingleAsync(row => row.Id == reception);
        Assert.Equal(
            hasRaw ? 1 : 2,
            await database.MeshPacketReceptions.CountAsync(row =>
                scenario.Receptions.Contains(row.Id)
            )
        );
        Assert.Null(stored.PacketId);
        Assert.Null(stored.HeardAt);
        Assert.Equal(hasRaw, stored.RawPacket is not null);
        Assert.StartsWith(reason, stored.DecodeError);
        Assert.False(await Process(ReportQueues.Content));
    }

    [GeographyTheory]
    [InlineData("")]
    [InlineData("82")]
    [InlineData("82ff")]
    [InlineData("02ff")]
    public async Task Verified_advert_and_appdata_bytes_survive_queue_ingestion(string appDataHex)
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(1, key);
        var at = DateTimeOffset.UtcNow;
        var advert = AdvertCodec.CreateSigned(
            key,
            checked((uint)at.ToUnixTimeSeconds()),
            Convert.FromHexString(appDataHex)
        );
        var encoded = Assert.IsType<byte[]>(
            AdvertCodec.Encode(advert).Match<object>(left: error => error, right: bytes => bytes)
        );
        var raw = Convert.ToHexStringLower(
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.Advert, encoded))
        );
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(scenario.Observer, raw, at),
            at
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        await using (var database = geographyDatabase.CreateDbContext())
        {
            var reception = await database
                .MeshPacketReceptions.Include(row => row.Packet)
                    .ThenInclude(packet => packet!.Content)
                .SingleAsync(row => row.Id == scenario.Receptions[0]);
            Assert.Equal(
                AdvertSignatureStatus.NotChecked,
                reception.Packet!.Content.SignatureVerification.Status
            );
            Assert.Null(reception.Packet.Content.SignatureVerification.CheckedAt);
            Assert.Null(reception.Packet.Content.PayloadFacts);
            var payload = Assert.IsType<AdvertPayload>(
                AdvertCodec
                    .Decode(reception.Packet.Content.Payload)
                    .Match<object>(left: error => error, right: value => value)
            );
            Assert.Equal(advert.PublicKey.ToArray(), payload.PublicKey.ToArray());
            Assert.Equal(advert.Timestamp, payload.Timestamp);
            Assert.Equal(advert.Signature.ToArray(), payload.Signature.ToArray());
            Assert.Equal(advert.AppData.ToArray(), payload.AppData.ToArray());
        }
        Assert.True(await Process(ReportQueues.Content));
        await using var projected = geographyDatabase.CreateDbContext();
        var stored = await projected
            .MeshPacketReceptions.Where(row => row.Id == scenario.Receptions[0])
            .Select(row => row.Packet!.Content)
            .SingleAsync();
        Assert.Equal(AdvertSignatureStatus.Verified, stored.SignatureVerification.Status);
        Assert.Null(stored.SignatureVerification.FailureReason);
        Assert.NotNull(stored.SignatureVerification.CheckedAt);
        var node = await projected.MeshNodes.SingleAsync(item =>
            item.PublicKey == key.PublicKey.ToArray()
        );
        Assert.Equal(
            appDataHex == "82" ? (long?)advert.Timestamp : null,
            node.AdvertMetadataTimestamp
        );
    }

    [GeographyTheory]
    [InlineData("invalid", "InvalidSignature", AdvertSignatureStatus.InvalidSignature)]
    [InlineData("malformed", "MalformedAdvert:", AdvertSignatureStatus.Malformed)]
    [InlineData("unsupported", null, AdvertSignatureStatus.NotChecked)]
    public async Task Unverified_adverts_preserve_signature_fields_and_delivery(
        string kind,
        string? quarantineReason,
        AdvertSignatureStatus expectedStatus
    )
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(1, key);
        var at = DateTimeOffset.UtcNow;
        var raw = Convert.FromHexString(ObserverReports.CreateAdvert(key, 1, at));
        switch (kind)
        {
            case "invalid":
                raw[^1] ^= 1; // Alter signed app data without changing the wire structure.
                break;
            case "malformed":
                raw = raw[..3]; // Keep the wire packet decodable, but truncate its ADVERT body.
                break;
            case "unsupported":
                raw[0] |= 0x40;
                break;
        }
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(scenario.Observer, Convert.ToHexStringLower(raw), at),
            at
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.True(await Process(ReportQueues.Content));
        Assert.False(await Process(ReportQueues.Content));

        await using var database = geographyDatabase.CreateDbContext();
        var receptionId = scenario.Receptions[0];
        var reception = await database
            .MeshPacketReceptions.Include(row => row.Packet)
                .ThenInclude(packet => packet!.Content)
            .SingleAsync(row => row.Id == receptionId);
        Assert.Null(reception.DecodeError);
        Assert.Equal(raw, reception.Packet!.RawPacket);
        var signature = reception.Packet.Content.SignatureVerification;
        Assert.Equal(expectedStatus, signature.Status);
        if (expectedStatus == AdvertSignatureStatus.InvalidSignature)
        {
            Assert.Equal(AdvertSignatureErrorKind.SignatureMismatch, signature.FailureReason);
            Assert.NotNull(signature.CheckedAt);
        }
        else
        {
            Assert.Null(signature.FailureReason);
            Assert.Null(signature.CheckedAt);
        }
        Assert.False(
            await database.MeshNodes.AnyAsync(row => row.PublicKey == key.PublicKey.ToArray())
        );
        Assert.False(
            await database.NeighbourObservations.AnyAsync(row =>
                row.SourceReceptionId == receptionId
            )
        );
        var assessment = await database.ReceptionPathAssessments.SingleOrDefaultAsync(row =>
            row.ReceptionId == receptionId
        );
        var queue = await QueueAsync(database);
        var quarantined = await queue.ReadBatchAsync<QuarantinedReport>(settings.QuarantineQueue);
        if (quarantineReason is null)
        {
            Assert.NotNull(assessment);
            Assert.False(assessment.AdmitsNeighbourEvidence);
            Assert.Empty(quarantined);
        }
        else
        {
            Assert.Null(assessment);
            var failed = Assert.Single(quarantined).Message!;
            Assert.Equal(settings.ContentQueue, failed.SourceQueue);
            Assert.Equal(1, failed.Attempts);
            Assert.StartsWith(quarantineReason, failed.Reason);
        }
    }

    [GeographyFact]
    public async Task Ingestion_failure_after_writes_rolls_back_and_retry_creates_one_reception()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(1, key);
        var observer = scenario.Observer;
        var broker = scenario.Broker;
        var reception = scenario.Receptions[0];
        var at = DateTimeOffset.UtcNow;
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(observer, ObserverReports.CreateAdvert(key, 1, at), at),
            at
        );
        Assert.True(
            await Process(
                ReportQueues.Ingestion,
                ingestion: database => new FailingIngestionAfterWrite(
                    new ReportIngestionManager(database, SystemClock.Instance)
                )
            )
        );
        await using (var database = geographyDatabase.CreateDbContext())
        {
            Assert.False(await database.MeshPacketReceptions.AnyAsync(row => row.Id == reception));
        }

        Assert.True(await Process(ReportQueues.Ingestion));
        await using (var database = geographyDatabase.CreateDbContext())
        {
            var row = await database.MeshPacketReceptions.SingleAsync(row => row.Id == reception);
            Assert.NotNull(row.PacketId);
            Assert.Equal(
                1,
                await database.MeshPacketReceptions.CountAsync(row => row.Id == reception)
            );
        }
        Assert.True(await Process(ReportQueues.Content));
    }

    [GeographyFact]
    public async Task Queue_pipeline_preserves_arrival_and_rolls_back_content_side_effects()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(2, key);
        var observer = scenario.Observer;
        var broker = scenario.Broker;
        var first = scenario.Receptions[0];
        var second = scenario.Receptions[1];
        var at = DateTimeOffset.UtcNow;
        at = at.AddTicks(-(at.Ticks % 10)); // PostgreSQL timestamps retain microseconds.
        var raw = ObserverReports.CreateAdvert(key, 1, at.AddSeconds(301));
        await scenario.ReceiveAsync(settings, ObserverReports.Packet(observer, raw, at), at);
        await scenario.ReceiveAsync(
            settings,
            ObserverReports.Packet(observer, raw, at.AddSeconds(2)),
            at.AddSeconds(2),
            1
        );
        Assert.True(await Process(ReportQueues.Ingestion));
        Assert.True(await Process(ReportQueues.Ingestion));
        await using (var database = geographyDatabase.CreateDbContext())
        {
            var receptions = await database
                .MeshPacketReceptions.Where(row => row.Id == first || row.Id == second)
                .Include(row => row.Packet)
                .ToListAsync();
            Assert.Equal(2, receptions.Count);
            Assert.Single(receptions.Select(row => row.PacketId).Distinct());
            Assert.Equal(
                Instant.FromDateTimeOffset(at),
                receptions.Single(row => row.Id == first).ArrivedAt
            );
            Assert.Equal(
                Instant.FromDateTimeOffset(at.AddSeconds(2)),
                receptions.Single(row => row.Id == second).ArrivedAt
            );
            Assert.All(receptions, row => Assert.Null(row.HeardAt));
        }
        Assert.True(await Process(ReportQueues.Content));
        await using (var database = geographyDatabase.CreateDbContext())
        {
            Assert.Null(
                (
                    await database.MeshNodes.SingleAsync(node =>
                        node.PublicKey == key.PublicKey.ToArray()
                    )
                ).AdvertMetadataTimestamp
            );
        }
        Assert.True(
            await Process(ReportQueues.Content, database => new FailingAfterWrite(
                new AdvertNodeManager(database, SystemClock.Instance)
            ))
        );
        await using (var database = geographyDatabase.CreateDbContext())
        {
            Assert.Null(
                (
                    await database.MeshNodes.SingleAsync(node =>
                        node.PublicKey == key.PublicKey.ToArray()
                    )
                ).AdvertMetadataTimestamp
            );
        }
        Assert.True(await Process(ReportQueues.Content));
        await using (var database = geographyDatabase.CreateDbContext())
        {
            Assert.Equal(
                "synthetic-1",
                (
                    await database.MeshNodes.SingleAsync(node =>
                        node.PublicKey == key.PublicKey.ToArray()
                    )
                ).Name
            );
            Assert.Equal(
                2,
                await database.MeshPacketReceptions.CountAsync(row =>
                    row.Id == first || row.Id == second
                )
            );
        }
        Assert.False(await Process(ReportQueues.Content));
    }

    [GeographyFact]
    public async Task Queue_projects_generator_adverts_into_each_fixture_region()
    {
        using var key = AdvertSigningKey.Generate();
        await using var scenario = CreateScenario(4, key);
        var regions = new[] { "KUN", "PLQ", "SQQ", "VNO" };
        var at = DateTimeOffset.UtcNow;
        for (var round = 1; round <= regions.Length; round++)
        {
            var receivedAt = at.AddSeconds(round);
            var report = ObserverReports.Packet(
                scenario.Observer,
                ObserverReports.CreateAdvert(key, round, receivedAt),
                receivedAt
            );
            await scenario.ReceiveAsync(settings, report, receivedAt, round - 1);
            Assert.True(await Process(ReportQueues.Ingestion));
            Assert.True(await Process(ReportQueues.Content));
            await using var database = geographyDatabase.CreateDbContext();
            var node = await database.MeshNodes.SingleAsync(item =>
                item.PublicKey == key.PublicKey.ToArray()
            );
            Assert.Equal(
                regions[round - 1],
                (await database.Regions.SingleAsync(item => item.Id == node.LocationRegionId)).Code
            );
            Assert.Equal($"synthetic-{round}", node.Name);
            Assert.Equal(NodeRole.Repeater, node.Role);
            Assert.Equal(MeshNodeSourceType.ObservedAdvert, node.SourceType);
            Assert.Equal((long)receivedAt.ToUnixTimeSeconds(), node.AdvertMetadataTimestamp);
            var packetId = await database
                .MeshPacketReceptions.Where(row => row.Id == scenario.Receptions[round - 1])
                .Select(row => row.PacketId)
                .SingleAsync();
            Assert.NotNull(packetId);
            Assert.Equal(packetId, node.LatestAdvertPacketId);
            Assert.Null(node.LatestAdvertHeardAt);
        }
    }

    private static async Task CleanAsync(
        DeliveryDatabaseFactory databases,
        Guid[] receptions,
        string broker,
        byte[] observer,
        IReadOnlyCollection<byte[]> nodes
    )
    {
        await using var database = databases.CreateDbContext();
        var packetIds = await database
            .MeshPacketReceptions.Where(row => receptions.Contains(row.Id))
            .Select(row => row.PacketId)
            .ToListAsync();
        var contentIds = await database
            .MeshPackets.Where(row => packetIds.Contains(row.Id))
            .Select(row => row.ContentId)
            .ToListAsync();
        await database
            .ReceptionPathAssessments.Where(row => receptions.Contains(row.ReceptionId))
            .ExecuteDeleteAsync();
        await database
            .NeighbourObservations.Where(row => receptions.Contains(row.SourceReceptionId))
            .ExecuteDeleteAsync();
        await database
            .MeshPackets.Where(row => packetIds.Contains(row.Id))
            .ExecuteUpdateAsync(setters =>
                setters.SetProperty(row => row.LastPathStepId, (Guid?)null)
            );
        await database.PathHops.Where(row => packetIds.Contains(row.PacketId)).ExecuteDeleteAsync();
        var steps = await database
            .PathSteps.Where(row => contentIds.Contains(row.ContentId))
            .OrderByDescending(row => row.Position)
            .ToArrayAsync();
        foreach (var step in steps)
        {
            await database.PathSteps.Where(row => row.Id == step.Id).ExecuteDeleteAsync();
        }
        await database
            .MeshPacketReceptions.Where(row => receptions.Contains(row.Id))
            .ExecuteDeleteAsync();
        foreach (var node in nodes)
        {
            await database.MeshNodes.Where(row => row.PublicKey == node).ExecuteDeleteAsync();
        }
        await database.MeshPackets.Where(row => packetIds.Contains(row.Id)).ExecuteDeleteAsync();
        await database
            .PacketContents.Where(row => contentIds.Contains(row.Id))
            .ExecuteDeleteAsync();
        await database.Observers.Where(row => row.PublicKey == observer).ExecuteDeleteAsync();
        await database.Brokers.Where(row => row.Endpoint == broker).ExecuteDeleteAsync();
    }
}
