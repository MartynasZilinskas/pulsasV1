using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgmq;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Concurrent_completions_keep_each_history_at_its_own_limit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var receptionId = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Ack, [1, 2, 3, 4])),
            DateTimeOffset.UtcNow,
            token
        );

        var settings = database.Options;
        var ingestion = settings.IngestionQueue;
        var content = settings.ContentQueue;
        var quarantine = settings.QuarantineQueue;
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var queue = new NpgmqClient(source);
        // Equal archive timestamps exercise the ID tie-break. Lower-ID new archives must
        // nevertheless outrank these old entries, regardless of original enqueue order.
        foreach (var name in new[] { ingestion, content })
        {
            await using var seed = source.CreateCommand(
                $"""
                INSERT INTO pgmq.a_{name} (msg_id, archived_at, vt)
                SELECT n, '2000-01-01 UTC', now() FROM generate_series(10001, 15000) n
                """
            );
            await seed.ExecuteNonQueryAsync(token);
        }
        await using (
            var seed = source.CreateCommand(
                $"INSERT INTO pgmq.q_{quarantine} (vt) SELECT now() FROM generate_series(1, 500)"
            )
        )
        {
            await seed.ExecuteNonQueryAsync(token);
        }

        var ingressWork = await EnqueueAsync(ingestion, 2);
        var contentWork = await EnqueueAsync(content, 3);
        var pendingIngestion = await queue.SendAsync(ingestion, "{}", token);
        var pendingContent = await queue.SendAsync(content, "{}", token);
        await queue.SetVtAsync(ingestion, pendingIngestion, 3600, token);
        await queue.SetVtAsync(content, pendingContent, 3600, token);

        var completed = await Task.WhenAll(
            ingressWork
                .Select(_ => ProcessAsync(ingestion))
                .Concat(contentWork.Select(_ => ProcessAsync(content)))
        );
        Assert.All(completed, result => Assert.True(result));

        await AssertArchiveAsync(ingestion, ingressWork);
        await AssertArchiveAsync(content, contentWork);
        Assert.Equal(
            Enumerable.Range(6, 500).Select(id => (long)id),
            await ReadIdsAsync($"q_{quarantine}")
        );
        Assert.Equal(new[] { pendingIngestion }, await ReadIdsAsync($"q_{ingestion}"));
        Assert.Equal(new[] { pendingContent }, await ReadIdsAsync($"q_{content}"));
        await using var verified = database.CreateDbContext();
        Assert.Equal(receptionId, (await verified.MeshPacketReceptions.SingleAsync(token)).Id);
        Assert.Single(await verified.MeshPackets.ToArrayAsync(token));
        Assert.Single(await verified.ReceptionPathAssessments.ToArrayAsync(token));

        async Task<long[]> EnqueueAsync(string name, int count)
        {
            var ids = new long[count];
            for (var index = 0; index < count; index++)
            {
                ids[index] = await queue.SendAsync(
                    name,
                    "{}",
                    new Dictionary<string, object> { ["x-pgmq-group"] = $"history-{index}" },
                    token
                );
            }
            return ids;
        }

        async Task<bool> ProcessAsync(string name)
        {
            await using var worker = database.CreateDbContext();
            return await CreateProcessor(database, worker).ProcessNextAsync(name, token);
        }

        async Task AssertArchiveAsync(string name, long[] work)
        {
            // The one existing real archive is newer than the seed, too.
            var dropped = 1 + work.Length;
            var expected = new[] { 1L }
                .Concat(work)
                .Concat(Enumerable.Range(10001 + dropped, 5000 - dropped).Select(id => (long)id));
            Assert.Equal(expected, await ReadIdsAsync($"a_{name}"));
        }

        async Task<long[]> ReadIdsAsync(string table)
        {
            await using var command = source.CreateCommand(
                $"SELECT msg_id FROM pgmq.{table} ORDER BY msg_id"
            );
            await using var reader = await command.ExecuteReaderAsync(token);
            var ids = new List<long>();
            while (await reader.ReadAsync(token))
            {
                ids.Add(reader.GetInt64(0));
            }
            return [.. ids];
        }
    }

    [PgmqFact]
    public async Task Archive_retains_the_last_completion_even_when_its_transaction_started_first()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        database.Options.ArchiveRetentionCount = 1;
        var at = DateTimeOffset.UtcNow;
        var earlier = Guid.CreateVersion7();
        var later = Guid.CreateVersion7();
        await CaptureAsync(earlier, 1);
        await CaptureAsync(later, 2);

        var gate = new PauseContentSave();
        await using var first = database.CreateDbContext(gate);
        var firstWork = CreateProcessor(database, first)
            .ProcessNextAsync(database.Options.ContentQueue, token);
        try
        {
            await gate.Entered.Task.WaitAsync(token);
            await using var second = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, second)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
            Assert.Equal(later, await ReadOnlyArchivedReceptionAsync());
        }
        finally
        {
            gate.Release.TrySetResult();
            Assert.True(await firstWork);
        }

        Assert.Equal(earlier, await ReadOnlyArchivedReceptionAsync());

        async Task CaptureAsync(Guid id, byte value)
        {
            var raw = PacketCodec.Encode(
                PacketCodec.Create(RouteType.Direct, PacketType.Ack, [value, 0, 0, 0])
            );
            await ReceiveAsync(database, observer, raw, id, at.AddSeconds(value), token);
            await using var worker = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        async Task<Guid> ReadOnlyArchivedReceptionAsync()
        {
            await using var source = NpgsqlDataSource.Create(database.ConnectionString);
            await using var command = source.CreateCommand(
                $"SELECT message #>> '{{}}' FROM pgmq.a_{database.Options.ContentQueue}"
            );
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            var work = JsonSerializer.Deserialize<ContentWork>(reader.GetString(0));
            Assert.NotNull(work);
            Assert.False(await reader.ReadAsync(token));
            return work.ReceptionId;
        }
    }

    private class PauseContentSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return result;
        }
    }
}
