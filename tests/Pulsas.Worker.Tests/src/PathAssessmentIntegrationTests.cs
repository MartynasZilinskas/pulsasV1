using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Funcky;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using NodaTime.Text;
using Npgmq;
using Npgsql;
using Pulsas.Gateway.ApiService;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Regions;
using Pulsas.TrafficGenerator;
using Pulsas.TrafficGenerator.Simulation;
using Pulsas.Worker.ApiService.Delivery;
using Pulsas.Worker.Tests.Simulation;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Database_clones_isolate_rows_and_queues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var first = await databases.CreateAsync(token);
        await SeedRegionAsync(first, token);
        await using var source = NpgsqlDataSource.Create(first.ConnectionString);
        var queue = new NpgmqClient(source);
        await queue.SendAsync(
            first.Options.ContentQueue,
            new ContentWork(Guid.NewGuid()),
            new Dictionary<string, object> { ["x-pgmq-group"] = "isolation" },
            token
        );

        await using var second = await databases.CreateAsync(token);
        await using var db = second.CreateDbContext();
        Assert.False(await db.Regions.AnyAsync(token));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(token));
        await using var other = NpgsqlDataSource.Create(second.ConnectionString);
        Assert.Equal(0L, await CountAsync(other, $"pgmq.q_{second.Options.ContentQueue}", token));
        Assert.Equal(1L, await CountAsync(source, $"pgmq.q_{first.Options.ContentQueue}", token));
        // Creating the same queue name in the other database must not touch the first.
        await new NpgmqClient(other).CreateQueueAsync(first.Options.ContentQueue, token);
        Assert.Equal(0L, await CountAsync(other, $"pgmq.q_{first.Options.ContentQueue}", token));
        Assert.Equal(1L, await CountAsync(source, $"pgmq.q_{first.Options.ContentQueue}", token));
    }

    [PgmqFact]
    public async Task Signed_advert_flows_through_queues_and_archives_reception_snapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cancellationToken = timeout.Token;
        await using var database = await databases.CreateAsync(cancellationToken);
        using var sender = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var raw = ObserverReports.CreateAdvert(sender, 1, at);
        var receptionId = Guid.CreateVersion7();

        await using (var db = database.CreateDbContext())
        {
            await db.Regions.AddAsync(
                new StoredRegion
                {
                    Id = Guid.CreateVersion7(),
                    Code = "TST",
                    CountryCode = "LT",
                },
                cancellationToken
            );
            await db.SaveChangesAsync(cancellationToken);
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    receptionId,
                    [
                        .. ObserverReports.Packet(
                            new(
                                Convert.ToHexStringLower(observer.PublicKey.AsSpan()),
                                "synthetic-observer"
                            ),
                            raw,
                            at
                        ),
                    ],
                    "meshcore/TST/"
                        + Convert.ToHexStringLower(observer.PublicKey.AsSpan())
                        + "/packets",
                    "ws://synthetic.invalid/mqtt",
                    at
                ),
                cancellationToken
            );

            var settings = database.Options;
            var processor = new ReportQueueProcessor(
                db,
                new ReportIngestionManager(db, SystemClock.Instance),
                new AdvertNodeManager(db, SystemClock.Instance),
                new GroupTextManager(db, [], SystemClock.Instance),
                Options.Create(settings),
                NullLogger<ReportQueueProcessor>.Instance,
                new PathAssessmentManager(db, SystemClock.Instance, new()),
                new PacketPayloadManager(SystemClock.Instance),
                new ObserverStatusManager(db, SystemClock.Instance)
            );
            Assert.True(
                await processor.ProcessNextAsync(settings.IngestionQueue, cancellationToken)
            );
            Assert.True(await processor.ProcessNextAsync(settings.ContentQueue, cancellationToken));
        }
        Assert.Empty(database.KnowledgeReads.Commands);

        await using var verified = database.CreateDbContext();
        var reception = await verified
            .MeshPacketReceptions.Include(row => row.Packet)
            .SingleAsync(row => row.Id == receptionId, cancellationToken);
        Assert.Null(reception.HeardAt);
        Assert.NotNull(reception.Packet);
        var assessment = await verified.ReceptionPathAssessments.SingleAsync(
            row => row.ReceptionId == receptionId,
            cancellationToken
        );
        Assert.True(assessment.AdmitsNeighbourEvidence);
        using var result = JsonDocument.Parse(assessment.Result);
        Assert.Equal("FloodHistory", result.RootElement.GetProperty("Kind").GetString());
        Assert.Equal("Empty", result.RootElement.GetProperty("Status").GetString());
        Assert.Empty(result.RootElement.GetProperty("Hops").EnumerateArray());
        // A direct replay is also a no-op, not only replay through the queue guard.
        await using (var replay = database.CreateDbContext())
        {
            await using var transaction = await replay.Database.BeginTransactionAsync(
                cancellationToken
            );
            var resultBefore = assessment.Result;
            var replayResult = await new PathAssessmentManager(
                replay,
                SystemClock.Instance,
                new(1)
            ).AssessReceptionAsync(new(receptionId), cancellationToken);
            Assert.True(replayResult.Match(left: _ => false, right: _ => true));
            Assert.Empty(database.KnowledgeReads.Commands);
            Assert.False(replay.ChangeTracker.HasChanges());
            Assert.Equal(
                resultBefore,
                await replay
                    .ReceptionPathAssessments.Where(row => row.ReceptionId == receptionId)
                    .Select(row => row.Result)
                    .SingleAsync(cancellationToken)
            );
        }
        var observation = Assert.Single(
            await verified.NeighbourObservations.ToListAsync(cancellationToken)
        );
        Assert.Equal(receptionId, observation.SourceReceptionId);
        Assert.Equal(reception.Packet.Id, observation.SourcePacketId);
        Assert.Null(observation.FirstHopPrefix);
        Assert.Single(
            await verified
                .MeshNodes.Where(n => n.AdvertMetadataTimestamp != null)
                .ToListAsync(cancellationToken)
        );

        await using var queueSource = NpgsqlDataSource.Create(database.ConnectionString);
        Assert.Equal(
            0L,
            await CountAsync(
                queueSource,
                $"pgmq.q_{database.Options.IngestionQueue}",
                cancellationToken
            )
        );
        Assert.Equal(
            0L,
            await CountAsync(
                queueSource,
                $"pgmq.q_{database.Options.ContentQueue}",
                cancellationToken
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                queueSource,
                $"pgmq.a_{database.Options.IngestionQueue}",
                cancellationToken
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                queueSource,
                $"pgmq.a_{database.Options.ContentQueue}",
                cancellationToken
            )
        );
    }

    [PgmqFact]
    public async Task Manager_requires_delivery_transaction_and_rejects_missing_packet()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await using var db = database.CreateDbContext();
        var manager = new PathAssessmentManager(db, SystemClock.Instance, new());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.AssessReceptionAsync(new(Guid.NewGuid()), token)
        );

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var result = await manager.AssessReceptionAsync(new(Guid.NewGuid()), token);
        Assert.True(
            result.Match(
                left: error =>
                    error is IPathAssessmentManager.AssessReceptionError.MissingReceptionPacket,
                right: _ => false
            )
        );
        Assert.Equal(0, database.KnowledgeReads.Count);
        Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [PgmqFact]
    public async Task Manager_rejects_existing_reception_without_packet_without_staging_writes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var receptionId = Guid.CreateVersion7();
        var raw = PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Request, [1]));
        await ReceiveAsync(database, observer, raw, receptionId, DateTimeOffset.UtcNow, token);
        await using var db = database.CreateDbContext();
        Assert.True(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var reception = await db.MeshPacketReceptions.SingleAsync(
            row => row.Id == receptionId,
            token
        );
        reception.PacketId = null;
        reception.Packet = null;
        await db.SaveChangesAsync(token);
        var knowledgeReadsBefore = database.KnowledgeReads.Count;

        var result = await new PathAssessmentManager(
            db,
            SystemClock.Instance,
            new()
        ).AssessReceptionAsync(new(receptionId), token);

        Assert.True(
            result.Match(
                left: error =>
                    error is IPathAssessmentManager.AssessReceptionError.MissingReceptionPacket,
                right: _ => false
            )
        );
        Assert.Equal(knowledgeReadsBefore, database.KnowledgeReads.Count);
        Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [PgmqFact]
    public async Task Manager_returns_save_failure_with_original_cause()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var receptionId = await IngestDirectReceptionAsync(database, token);
        var cause = new DbUpdateException("synthetic-sensitive-save-details");
        await using var db = database.CreateDbContext(new FailAssessmentSave(cause));
        await using var transaction = await db.Database.BeginTransactionAsync(token);

        var result = await new PathAssessmentManager(
            db,
            SystemClock.Instance,
            new()
        ).AssessReceptionAsync(new(receptionId), token);

        var failure = result.Match(
            left: error =>
                error switch
                {
                    IPathAssessmentManager.AssessReceptionError.SaveFailed failed => failed,
                    _ => throw new InvalidOperationException("Expected save failure."),
                },
            right: _ => throw new InvalidOperationException("Expected save failure.")
        );
        Assert.Same(cause, failure.Cause);
        Assert.Equal("SaveFailed", failure.ToString());
        Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
    }

    [PathPgmqTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manager_propagates_unexpected_save_exceptions_and_cancellation(bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var receptionId = await IngestDirectReceptionAsync(database, token);
        Exception cause = cancel
            ? new OperationCanceledException(token)
            : new InvalidOperationException("synthetic unexpected failure");
        await using var db = database.CreateDbContext(new FailAssessmentSave(cause));
        await using var transaction = await db.Database.BeginTransactionAsync(token);

        var thrown = await Record.ExceptionAsync(() =>
            new PathAssessmentManager(db, SystemClock.Instance, new()).AssessReceptionAsync(
                new(receptionId),
                token
            )
        );

        Assert.Same(cause, thrown);
        Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
    }

    private static async Task<Guid> IngestDirectReceptionAsync(
        TestDatabase database,
        CancellationToken cancellationToken
    )
    {
        await SeedRegionAsync(database, cancellationToken);
        using var observer = AdvertSigningKey.Generate();
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Request, [1])),
            receptionId,
            DateTimeOffset.UtcNow,
            cancellationToken
        );
        await using var db = database.CreateDbContext();
        Assert.True(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, cancellationToken)
        );
        return receptionId;
    }

    [PgmqFact]
    public async Task Manager_propagates_cancellation_without_staging_writes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await using var db = database.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PathAssessmentManager(db, SystemClock.Instance, new()).AssessReceptionAsync(
                new(Guid.NewGuid()),
                cancellation.Token
            )
        );

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Direct_manager_uses_injected_clock_and_propagates_decode_failure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var receptionId = Guid.CreateVersion7();
        var raw = PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Request, [1]));
        await ReceiveAsync(database, observer, raw, receptionId, DateTimeOffset.UtcNow, token);
        await using var db = database.CreateDbContext();
        Assert.True(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );
        var clock = new FixedAssessmentClock(Instant.FromUtc(2026, 11, 12, 1, 0));

        await using (var transaction = await db.Database.BeginTransactionAsync(token))
        {
            var result = await new PathAssessmentManager(db, clock, new()).AssessReceptionAsync(
                new(receptionId),
                token
            );
            Assert.True(result.Match(left: _ => false, right: _ => true));
            Assert.Equal(
                clock.GetCurrentInstant(),
                (await db.ReceptionPathAssessments.SingleAsync(token)).AssessedAt
            );
            await transaction.RollbackAsync(token);
        }
        db.ChangeTracker.Clear();

        await using (var transaction = await db.Database.BeginTransactionAsync(token))
        {
            var reception = await db
                .MeshPacketReceptions.Include(row => row.Packet)
                .SingleAsync(row => row.Id == receptionId, token);
            reception.Packet!.RawPacket = [];
            await db.SaveChangesAsync(token);
            var knowledgeReadsBefore = database.KnowledgeReads.Count;

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new PathAssessmentManager(db, clock, new()).AssessReceptionAsync(
                    new(receptionId),
                    token
                )
            );

            Assert.Contains("InvalidPacketLength", exception.Message);
            Assert.Equal(knowledgeReadsBefore, database.KnowledgeReads.Count);
            Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
        }
    }

    private class FixedAssessmentClock(Instant instant) : IClock
    {
        public Instant GetCurrentInstant() => instant;
    }

    private static async Task<long> CountAsync(
        NpgsqlDataSource source,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var command = source.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    [PgmqFact]
    public async Task Independent_advert_support_selects_one_prefix_candidate_but_two_supporters_are_ambiguous()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var candidate = AdvertSigningKey.Generate();
        using var advertiser = GenerateExcludingPrefix(candidate.PublicKey[0]);
        var at = DateTimeOffset.UtcNow;

        using var catalogueObserver = AdvertSigningKey.Generate();
        await ReceiveAndProcessAsync(
            database,
            catalogueObserver,
            SignedAdvert(candidate, at),
            at,
            token
        );
        var advertiserRaw = SignedAdvert(advertiser, at);
        using var collision = GenerateWithPrefix(candidate.PublicKey[0]);
        var targetRaw = SignedAdvertWithFirstHop(
            advertiser,
            at.AddSeconds(1),
            [candidate.PublicKey[0]]
        );
        using var candidateSeedObserver = AdvertSigningKey.Generate();
        await ReceiveAndProcessAsync(
            database,
            candidateSeedObserver,
            SignedAdvert(candidate, at.AddSeconds(-2)),
            at.AddSeconds(-2),
            token
        );

        var sourceId = await ReceiveAndProcessAsync(database, observer, advertiserRaw, at, token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            advertiserRaw,
            at.AddTicks(1),
            token,
            observerOverride: true
        );
        var targetId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(1),
            token
        );
        var first = await ReadAssessmentAsync(database, targetId, token);
        var hop = Assert.Single(first.RootElement.GetProperty("Hops").EnumerateArray().ToArray());
        Assert.Equal("Unresolved", hop.GetProperty("Outcome").GetString());
        Assert.Single(hop.GetProperty("Candidates").EnumerateArray());
        Assert.All(hop.GetProperty("Candidates").EnumerateArray(), item =>
            Assert.Equal("Weak", item.GetProperty("Confidence").GetString())
        );
        var originalSnapshot = await ReadSnapshotTextAsync(database, targetId, token);

        // A later catalogue collision invalidates the previously unique cached membership, but
        // historical reception JSON remains exactly as assessed.
        await ReceiveAndProcessAsync(
            database,
            candidateSeedObserver,
            SignedAdvert(collision, at),
            at,
            token
        );
        var afterCollisionId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(1).AddTicks(1),
            token
        );
        using (var afterCollision = await ReadAssessmentAsync(database, afterCollisionId, token))
        {
            var collisionHop = Assert.Single(
                afterCollision.RootElement.GetProperty("Hops").EnumerateArray().ToArray()
            );
            Assert.Equal("Ambiguous", collisionHop.GetProperty("Outcome").GetString());
            Assert.Equal(2, collisionHop.GetProperty("Candidates").GetArrayLength());
        }
        Assert.Equal(originalSnapshot, await ReadSnapshotTextAsync(database, targetId, token));

        // A second independently signed advertiser, heard by a distinct observer, supports one
        // candidate through its first-hop prefix. The target is different content, so it is eligible.
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(candidate, at.AddSeconds(2)),
            at.AddSeconds(2),
            token
        );
        var supportedId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(3),
            token
        );
        using var supported = await ReadAssessmentAsync(database, supportedId, token);
        var supportedHop = Assert.Single(
            supported.RootElement.GetProperty("Hops").EnumerateArray().ToArray()
        );
        Assert.Equal("Resolved", supportedHop.GetProperty("Outcome").GetString());
        var supportedCandidates = supportedHop.GetProperty("Candidates").EnumerateArray().ToArray();
        var selected = Assert.Single(supportedCandidates, item =>
            item.GetProperty("PublicKey").GetString()
            == Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
        );
        Assert.True(selected.GetProperty("Selected").GetBoolean());
        Assert.DoesNotContain(supportedCandidates, item =>
            item.GetProperty("Selected").GetBoolean()
            && item.GetProperty("PublicKey").GetString()
                != Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
        );
        Assert.Equal(
            Convert.ToHexStringLower(candidate.PublicKey.AsSpan()),
            selected.GetProperty("PublicKey").GetString()
        );
        Assert.Equal("Strong", selected.GetProperty("Confidence").GetString());
        var provenance = Assert.Single(selected.GetProperty("Supports").EnumerateArray().ToArray());
        Assert.Equal(
            Convert.ToHexStringLower(candidate.PublicKey.AsSpan()),
            provenance.GetProperty("FromKey").GetString()
        );
        Assert.Equal(
            Convert.ToHexStringLower(observer.PublicKey.AsSpan()),
            provenance.GetProperty("ToKey").GetString()
        );
        Assert.Equal("AdvertToObserver", provenance.GetProperty("Basis").GetString());
        Assert.Equal("Outgoing", provenance.GetProperty("Side").GetString());
        Assert.Equal(1, provenance.GetProperty("Count").GetInt32());

        var sameBytesLaterId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(3).AddTicks(1),
            token
        );
        using var improved = await ReadAssessmentAsync(database, sameBytesLaterId, token);
        var improvedCandidate = Assert.Single(
            Assert
                .Single(improved.RootElement.GetProperty("Hops").EnumerateArray().ToArray())
                .GetProperty("Candidates")
                .EnumerateArray()
                .ToArray(),
            item =>
                item.GetProperty("PublicKey").GetString()
                == Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
        );
        Assert.Equal("Strong", improvedCandidate.GetProperty("Confidence").GetString());
        Assert.Equal(
            await ReadPacketIdAsync(database, targetId, token),
            await ReadPacketIdAsync(database, sameBytesLaterId, token)
        );
        Assert.Equal(
            await ReadContentIdAsync(database, targetId, token),
            await ReadContentIdAsync(database, sameBytesLaterId, token)
        );
        Assert.Equal(originalSnapshot, await ReadSnapshotTextAsync(database, targetId, token));

        // The signed source's own reception admits an observation, but a later packet with the
        // same payload/content cannot use that observation to resolve its own path.
        var sameContentRaw = SignedAdvertWithFirstHop(
            advertiser,
            at.AddSeconds(6),
            [candidate.PublicKey[0]]
        );
        using var isolatedObserver = AdvertSigningKey.Generate();
        var sameContentFirst = await ReceiveAndProcessAsync(
            database,
            isolatedObserver,
            sameContentRaw,
            at.AddSeconds(6),
            token
        );
        var sameContentSecond = await ReceiveAndProcessAsync(
            database,
            isolatedObserver,
            sameContentRaw,
            at.AddSeconds(6).AddTicks(1),
            token
        );
        using var sameContentResult = await ReadAssessmentAsync(database, sameContentSecond, token);
        var sameContentCandidate = Assert.Single(
            Assert
                .Single(
                    sameContentResult.RootElement.GetProperty("Hops").EnumerateArray().ToArray()
                )
                .GetProperty("Candidates")
                .EnumerateArray()
                .ToArray(),
            item =>
                item.GetProperty("PublicKey").GetString()
                == Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
        );
        Assert.Equal("Weak", sameContentCandidate.GetProperty("Confidence").GetString());
        Assert.Empty(sameContentCandidate.GetProperty("Supports").EnumerateArray());
        Assert.Contains(
            sameContentFirst,
            await ReadObservationSourceReceptionsAsync(database, token)
        );

        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(collision, at.AddSeconds(4)),
            at.AddSeconds(4),
            token
        );
        var ambiguousId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(5),
            token
        );
        using var ambiguous = await ReadAssessmentAsync(database, ambiguousId, token);
        var ambiguousHop = Assert.Single(
            ambiguous.RootElement.GetProperty("Hops").EnumerateArray().ToArray()
        );
        Assert.Equal("Ambiguous", ambiguousHop.GetProperty("Outcome").GetString());
        Assert.DoesNotContain(ambiguousHop.GetProperty("Candidates").EnumerateArray(), item =>
            item.GetProperty("Selected").GetBoolean()
        );
        Assert.Contains(sourceId, await ReadObservationSourceReceptionsAsync(database, token));
        var excludedKey = Convert.ToHexStringLower(collision.PublicKey.AsSpan());
        await AdminAsync(database, 0, ["exclude", excludedKey, "--confirm", excludedKey], token);
        var stillAmbiguous = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(9),
            token
        );
        using var filtered = await ReadAssessmentAsync(database, stillAmbiguous, token);
        Assert.Equal(
            "Ambiguous",
            filtered.RootElement.GetProperty("Hops")[0].GetProperty("Outcome").GetString()
        );
        await using var verifyPolicy = database.CreateDbContext();
        Assert.False(
            await verifyPolicy.ResolvedHops.AnyAsync(h => h.ReceptionId == stillAmbiguous, token)
        );
    }

    [PgmqFact]
    public async Task Incoming_support_is_directed_and_selected_winners_do_not_bootstrap_adjacent_hops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var advertiser = GenerateExcludingPrefix(candidate.PublicKey[0]);
        using var observer = AdvertSigningKey.Generate();
        using var helper = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;

        await ReceiveAndProcessAsync(database, helper, SignedAdvert(candidate, at), at, token);
        var sourceId = await ReceiveAndProcessAsync(
            database,
            candidate,
            SignedAdvert(advertiser, at),
            at,
            token
        );
        // Another observation of the same directed pair must not replace the first one.
        var prefixSourceId = await ReceiveAndProcessAsync(
            database,
            helper,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(1), [candidate.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        var knowledgeReadsBefore = database.KnowledgeReads.Count;
        // Same content as sourceId, but with a different wire path. Its observation would
        // match this incoming pair if it were not excluded in the knowledge query.
        var targetId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(advertiser, at, [candidate.PublicKey[0]]),
            at.AddSeconds(2),
            token
        );
        var knowledgeCommands = database
            .KnowledgeReads.Commands.Skip(knowledgeReadsBefore)
            .ToArray();
        var knowledgeCommand = Assert.Single(knowledgeCommands);
        Assert.Contains("node_information", knowledgeCommand);
        Assert.Contains("neighbour_observations", knowledgeCommand);
        Assert.Contains("reception_path_assessments", knowledgeCommand);
        Assert.Contains("GROUP BY", knowledgeCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ORDER BY", knowledgeCommand, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LIMIT", knowledgeCommand, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("get_byte(", knowledgeCommand);
        Assert.Contains("\"FirstHopPrefix\", 0)", knowledgeCommand);
        Assert.Matches("""\."ContentId" <> @""", knowledgeCommand);
        Assert.Equal(
            await ReadContentIdAsync(database, sourceId, token),
            await ReadContentIdAsync(database, targetId, token)
        );
        using (var assessment = await ReadAssessmentAsync(database, targetId, token))
        {
            var hop = Assert.Single(assessment.RootElement.GetProperty("Hops").EnumerateArray());
            var result = Assert.Single(hop.GetProperty("Candidates").EnumerateArray());
            Assert.Equal("Strong", result.GetProperty("Confidence").GetString());
            Assert.True(result.GetProperty("Selected").GetBoolean());
            var support = Assert.Single(result.GetProperty("Supports").EnumerateArray());
            Assert.Equal("Incoming", support.GetProperty("Side").GetString());
            Assert.Equal("AdvertToUniqueFirstForwarder", support.GetProperty("Basis").GetString());
            Assert.Equal(
                Convert.ToHexStringLower(advertiser.PublicKey.AsSpan()),
                support.GetProperty("FromKey").GetString()
            );
            Assert.Equal(
                Convert.ToHexStringLower(candidate.PublicKey.AsSpan()),
                support.GetProperty("ToKey").GetString()
            );
            Assert.Equal(1, support.GetProperty("Count").GetInt32());
            await using var verified = database.CreateDbContext();
            var source = await verified.NeighbourObservations.SingleAsync(
                row => row.SourceReceptionId == prefixSourceId,
                token
            );
            Assert.Equal(candidate.PublicKey[0], source.FirstHopPrefix![0]);
            Assert.Equal(
                await verified
                    .MeshNodes.Where(row => row.PublicKey == advertiser.PublicKey.ToArray())
                    .Select(row => row.Id)
                    .SingleAsync(token),
                source.AdvertiserNodeId
            );
        }

        // A→C cannot support C→A. This target has neither a matching incoming nor outgoing edge.
        var reverseId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(candidate, at.AddSeconds(2), [advertiser.PublicKey[0]]),
            at.AddSeconds(2),
            token
        );
        using (var reverse = await ReadAssessmentAsync(database, reverseId, token))
        {
            var result = Assert.Single(
                Assert
                    .Single(reverse.RootElement.GetProperty("Hops").EnumerateArray())
                    .GetProperty("Candidates")
                    .EnumerateArray()
            );
            Assert.Equal("Weak", result.GetProperty("Confidence").GetString());
            Assert.Empty(result.GetProperty("Supports").EnumerateArray());
        }

        // A now has a colliding alternative. A→C can select A at position zero using singleton C,
        // but C must not then use the selected A as an incoming anchor (the original set is ambiguous).
        using var alternative = GenerateWithPrefix(advertiser.PublicKey[0]);
        await ReceiveAndProcessAsync(
            database,
            helper,
            SignedAdvert(alternative, at.AddSeconds(3)),
            at.AddSeconds(3),
            token
        );
        var noBootstrapId = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketWithDistinctPayloadPath([advertiser.PublicKey[0], candidate.PublicKey[0]]),
            at.AddSeconds(4),
            token
        );
        using var noBootstrap = await ReadAssessmentAsync(database, noBootstrapId, token);
        var hops = noBootstrap.RootElement.GetProperty("Hops").EnumerateArray().ToArray();
        Assert.Equal(2, hops.Length);
        var selected = Assert.Single(hops[0].GetProperty("Candidates").EnumerateArray(), c =>
            c.GetProperty("Selected").GetBoolean()
        );
        Assert.Equal(
            Convert.ToHexStringLower(advertiser.PublicKey.AsSpan()),
            selected.GetProperty("PublicKey").GetString()
        );
        var supports = selected.GetProperty("Supports").EnumerateArray().ToArray();
        Assert.All(supports, support =>
        {
            Assert.Equal("Outgoing", support.GetProperty("Side").GetString());
            Assert.Equal(
                Convert.ToHexStringLower(advertiser.PublicKey.AsSpan()),
                support.GetProperty("FromKey").GetString()
            );
            Assert.Equal(
                Convert.ToHexStringLower(candidate.PublicKey.AsSpan()),
                support.GetProperty("ToKey").GetString()
            );
        });
        Assert.Equal(3, supports.Sum(s => s.GetProperty("Count").GetInt32()));
        Assert.Contains(supports, support =>
            support.GetProperty("Basis").GetString() == "AdvertToObserver"
            && support.GetProperty("Count").GetInt32() == 1
        );
        Assert.Contains(supports, support =>
            support.GetProperty("Basis").GetString() == "AdvertToUniqueFirstForwarder"
            && support.GetProperty("Count").GetInt32() == 2
        );
        var unpromoted = Assert.Single(hops[1].GetProperty("Candidates").EnumerateArray());
        Assert.True(unpromoted.GetProperty("Supports").GetArrayLength() == 0, hops[1].ToString());
        Assert.Equal("Weak", unpromoted.GetProperty("Confidence").GetString());
    }

    [PgmqFact]
    public async Task Role_change_applies_to_later_assessments_and_duplicate_content_work_is_a_noop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var repeater = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var sourceId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at,
            token
        );
        var raw = PacketWithDistinctPayloadPath([repeater.PublicKey[0]]);
        var originalId = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            at.AddSeconds(1),
            token
        );
        var originalJson = await ReadSnapshotTextAsync(database, originalId, token);
        var packetId = await ReadPacketIdAsync(database, originalId, token);
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);

        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at.AddSeconds(2), NodeRole.Client),
            at.AddSeconds(2),
            token
        );
        var laterId = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            at.AddSeconds(3),
            token
        );
        using (var later = await ReadAssessmentAsync(database, laterId, token))
        {
            var hop = Assert.Single(later.RootElement.GetProperty("Hops").EnumerateArray());
            Assert.Equal("Unknown", hop.GetProperty("Outcome").GetString());
            Assert.Empty(hop.GetProperty("Candidates").EnumerateArray());
        }
        Assert.Equal(packetId, await ReadPacketIdAsync(database, laterId, token));
        Assert.Equal(originalJson, await ReadSnapshotTextAsync(database, originalId, token));
        await using var verified = database.CreateDbContext();

        var snapshots = await verified.ReceptionPathAssessments.CountAsync(token);
        var observations = await verified.NeighbourObservations.CountAsync(token);
        var timestamps = verified
            .MeshNodes.OrderBy(n => n.Id)
            .Select(n => new { n.Id, n.ModifiedAt });
        var modifiedAt = await timestamps.ToArrayAsync(token);
        var queue = new NpgmqClient(source);
        var archives = await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token);
        // Re-deliver completed ADVERT work. The throwing decorator proves the assessment/effects path
        // is not entered again; successful archival is required, not a swallowed retry.
        await queue.SendAsync(
            database.Options.ContentQueue,
            new ContentWork(sourceId),
            new Dictionary<string, object> { ["x-pgmq-group"] = "completed-advert-replay" },
            token
        );
        await using (var replay = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, replay, failAfterAssessment: true)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
        Assert.Equal(
            0L,
            await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
        );
        Assert.Equal(
            archives + 1,
            await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
        );
        Assert.Equal(snapshots, await verified.ReceptionPathAssessments.CountAsync(token));
        Assert.Equal(observations, await verified.NeighbourObservations.CountAsync(token));
        Assert.Equal(modifiedAt, await timestamps.ToArrayAsync(token));
        Assert.Equal(originalJson, await ReadSnapshotTextAsync(database, originalId, token));
    }

    [PgmqFact]
    public async Task Prefix_edge_is_invalidated_by_new_collision_without_rewriting_prior_snapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var finalObserver = AdvertSigningKey.Generate();
        using var observerPrefixAnchor = GenerateExcludingPrefix(finalObserver.PublicKey[0]);
        using var firstForwarder = GenerateExcludingPrefix(finalObserver.PublicKey[0]);
        using var advertiser = GenerateExcludingPrefix(
            firstForwarder.PublicKey[0],
            finalObserver.PublicKey[0]
        );
        using var prefixCollision = GenerateWithPrefix(finalObserver.PublicKey[0]);
        using var collisionObserver = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;

        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(firstForwarder, at),
            at,
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observerPrefixAnchor,
            SignedAdvert(finalObserver, at),
            at.AddTicks(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observerPrefixAnchor,
            SignedAdvert(firstForwarder, at),
            at.AddTicks(1),
            token
        );
        var supportId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(
                firstForwarder,
                at.AddSeconds(1),
                [finalObserver.PublicKey[0]]
            ),
            at.AddSeconds(1),
            token
        );
        var targetRaw = SignedAdvertWithFirstHop(
            advertiser,
            at.AddSeconds(2),
            [firstForwarder.PublicKey[0]]
        );
        var earlierId = await ReceiveAndProcessAsync(
            database,
            finalObserver,
            targetRaw,
            at.AddSeconds(2),
            token
        );
        using var earlier = await ReadAssessmentAsync(database, earlierId, token);
        var earlierHops = earlier.RootElement.GetProperty("Hops").EnumerateArray().ToArray();
        Assert.Single(earlierHops);
        var earlierCandidates = earlierHops[0].GetProperty("Candidates").EnumerateArray().ToArray();
        var earlierCandidate = Assert.Single(earlierCandidates, candidate =>
            candidate.GetProperty("PublicKey").GetString()
            == Convert.ToHexStringLower(firstForwarder.PublicKey.AsSpan())
        );
        Assert.Equal("Strong", earlierCandidate.GetProperty("Confidence").GetString());
        var support = Assert.Single(
            earlierCandidate.GetProperty("Supports").EnumerateArray().ToArray()
        );
        Assert.Equal(
            Convert.ToHexStringLower(firstForwarder.PublicKey.AsSpan()),
            support.GetProperty("FromKey").GetString()
        );
        Assert.Equal(
            Convert.ToHexStringLower(finalObserver.PublicKey.AsSpan()),
            support.GetProperty("ToKey").GetString()
        );
        Assert.Equal("AdvertToUniqueFirstForwarder", support.GetProperty("Basis").GetString());
        Assert.Equal("Outgoing", support.GetProperty("Side").GetString());
        Assert.Equal(1, support.GetProperty("Count").GetInt32());
        await using (var observed = database.CreateDbContext())
        {
            Assert.True(
                await observed.NeighbourObservations.AnyAsync(
                    row => row.SourceReceptionId == supportId,
                    token
                )
            );
        }
        var earlierJson = await ReadSnapshotTextAsync(database, earlierId, token);
        var lookup = new ResolvedHopManager(database, database.Policy);
        var resolved = Assert.Single((await ProjectedAsync(lookup, earlierId, token)).Hops);
        Assert.Equal(earlierCandidate.GetProperty("NodeId").GetGuid(), resolved.NodeId);
        Assert.Equal(0, resolved.Position);
        Assert.Equal(
            resolved,
            Assert.Single(await lookup.ReadRepeaterAsync(new(resolved.NodeId, 1), token))
        );
        Assert.Empty(
            (await ProjectedAsync(new ResolvedHopManager(database, new()), earlierId, token)).Hops
        );

        // A wider probe must not borrow a first-hop observation disabled since ingestion.
        var wide = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.GroupText,
                [1, 2],
                firstForwarder.PublicKey.AsSpan(..2),
                2
            )
        );
        await using (var db = database.CreateDbContext())
        {
            var fromKey = firstForwarder.PublicKey.ToArray();
            var toKey = finalObserver.PublicKey.ToArray();
            var from = await db
                .MeshNodes.Where(n => n.PublicKey == fromKey)
                .Select(n => n.Id)
                .SingleAsync(token);
            var to = await db
                .MeshNodes.Where(n => n.PublicKey == toKey)
                .Select(n => n.Id)
                .SingleAsync(token);
            foreach (var minimum in new[] { 2, 1 })
            {
                database.Policy = new(minimum);
                var activity = Assert.Single(
                    await new NodeActivityManager(database, database.Policy).ReadActivityAsync(
                        [from],
                        token
                    )
                );
                Assert.Equal(
                    minimum == 1,
                    activity.Neighbors.Any(n => n.Id == to && n.Outgoing > 0)
                );
                var probe = await ReceiveAndProcessAsync(
                    database,
                    finalObserver,
                    wide,
                    at.AddMilliseconds(1500 + minimum),
                    token
                );
                using var result = await ReadAssessmentAsync(database, probe, token);
                Assert.Equal(
                    minimum == 1 ? "Resolved" : "Unresolved",
                    result.RootElement.GetProperty("Status").GetString()
                );
            }
        }

        var assessmentCommands = new ConcurrentQueue<string>();
        var gatewayReads = new TrafficReadInterceptor(command =>
        {
            if (
                command.CommandText.Contains(
                    "FROM reception_path_assessments",
                    StringComparison.Ordinal
                )
            )
            {
                assessmentCommands.Enqueue(command.CommandText);
            }
        });
        await using var gateway = GatewayApplication.Build(
            new() { EnvironmentName = "Development" },
            builder =>
            {
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Gateway:EnableReceptionReads"] = "true",
                        ["Gateway:CursorSigningKey"] = ReceptionGraphQLTests.TestCursorKey,
                        ["ConnectionStrings:pulsas"] = database.ConnectionString,
                    }
                );
                builder.Services.AddSingleton<IClock>(
                    new ReceptionBrowserClock(Instant.FromDateTimeOffset(at.AddHours(2)))
                );
                builder.Services.ConfigureDbContext<TrackingDbContext>(options =>
                    options.AddInterceptors(gatewayReads)
                );
            }
        );
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        await AssertLocalGraphQLOnlyAsync(client, earlierId, token);
        await AssertLegacyReceptionBrowserAsync(database, client, earlierId, token);
        var firstDetail = await ReadReceptionGraphQLAsync(client, earlierId, token);
        Assert.Equal(earlierId, firstDetail.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, firstDetail.GetProperty("heardAt").ValueKind);
        var firstAssessment = firstDetail.GetProperty("pathAssessment");
        Assert.Equal(
            "neighbours-reception-v2-min1",
            firstAssessment.GetProperty("policyVersion").GetString()
        );
        Assert.Equal("RESOLVED", firstAssessment.GetProperty("status").GetString());
        var firstHop = Assert.Single(firstAssessment.GetProperty("hops").EnumerateArray());
        var selected = firstHop.GetProperty("selectedCandidate");
        Assert.Equal(
            Convert.ToHexStringLower(firstForwarder.PublicKey.AsSpan()),
            selected.GetProperty("publicKey").GetString()
        );
        Assert.True(selected.GetProperty("supportCount").GetInt32() > 0);

        await ReceiveAndProcessAsync(
            database,
            collisionObserver,
            SignedAdvert(prefixCollision, at.AddSeconds(3)),
            at.AddSeconds(3),
            token
        );
        var laterId = await ReceiveAndProcessAsync(
            database,
            finalObserver,
            targetRaw,
            at.AddSeconds(4),
            token
        );
        using var later = await ReadAssessmentAsync(database, laterId, token);
        var laterHop = Assert.Single(
            later.RootElement.GetProperty("Hops").EnumerateArray().ToArray()
        );
        Assert.Equal("Unresolved", laterHop.GetProperty("Outcome").GetString());
        Assert.DoesNotContain(laterHop.GetProperty("Candidates").EnumerateArray(), candidate =>
            candidate.GetProperty("Confidence").GetString() == "Strong"
        );
        Assert.Equal(earlierJson, await ReadSnapshotTextAsync(database, earlierId, token));
        Assert.Equal(
            resolved,
            Assert.Single((await ProjectedAsync(lookup, earlierId, token)).Hops)
        );
        var noMatch = await ProjectedAsync(lookup, laterId, token);
        Assert.True(noMatch.Projected);
        Assert.Empty(noMatch.Hops);
        await using (var replay = database.CreateDbContext())
        {
            await using var tx = await replay.Database.BeginTransactionAsync(token);
            var manager = new PathAssessmentManager(replay, SystemClock.Instance, new(3));
            var repeated = await manager.AssessReceptionAsync(new(earlierId), token);
            Assert.True(repeated.Match(left: _ => false, right: _ => true));
            Assert.False(replay.ChangeTracker.HasChanges());
            await tx.CommitAsync(token);
        }
        await using (var setup = database.CreateDbContext())
        {
            await setup.ResolvedHops.ExecuteDeleteAsync(token);
            var missingIndex = await ProjectedAsync(lookup, earlierId, token);
            Assert.True(missingIndex.Projected);
            Assert.Empty(missingIndex.Hops);
            // The index is rebuilt only by the explicit administrative repair.
            await ResolvedHopProjection.RebuildAsync(setup, token);
            Assert.Equal(
                resolved,
                Assert.Single((await ProjectedAsync(lookup, earlierId, token)).Hops)
            );
            Assert.True((await ProjectedAsync(lookup, laterId, token)).Projected);
            await ResolvedHopProjection.RebuildAsync(setup, token);
            Assert.Equal(
                resolved,
                Assert.Single((await ProjectedAsync(lookup, earlierId, token)).Hops)
            );
            Assert.Empty((await ProjectedAsync(lookup, laterId, token)).Hops);
            Assert.Equal(earlierJson, await ReadSnapshotTextAsync(database, earlierId, token));
        }

        var secondDetail = await ReadReceptionGraphQLAsync(client, laterId, token);
        Assert.Equal(
            firstDetail.GetProperty("packetId").GetGuid(),
            secondDetail.GetProperty("packetId").GetGuid()
        );
        Assert.Equal(
            "UNRESOLVED",
            secondDetail.GetProperty("pathAssessment").GetProperty("status").GetString()
        );
        var after = await ReadReceptionGraphQLAsync(client, earlierId, token);
        Assert.Equal(firstDetail.GetRawText(), after.GetRawText());

        // The two conflicting snapshots remain attached to their own receptions on one path.
        var groups = new MeshPacketGroupReadManager(database, database.Policy);
        var selection = new IReceptionBrowserManager.ReceptionFilter([], [], [], null, null);
        var grouped = Assert.Single(
            (
                await groups.ReadHistoryAsync(new(selection, 1, AroundReceptionId: laterId), token)
            ).Rows
        );
        Assert.Equal(1, grouped.Matching!.PathCount);
        var evidence = await groups.ReadReceptionsAsync(
            new(grouped.Position.Id, selection, false, 3, null, null),
            token
        );
        Assert.Equal(new[] { earlierId, laterId }, evidence.Select(item => item.Reception.Id));
        Assert.Equal(evidence[0].PathKey, evidence[1].PathKey);

        var unsupportedId = await ReceiveAndProcessAsync(
            database,
            finalObserver,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Direct, PacketType.GroupText, [1, 2, 3])
            ),
            at.AddSeconds(5),
            token
        );
        var unsupported = await ReadReceptionGraphQLAsync(client, unsupportedId, token);
        Assert.Empty((await ProjectedAsync(lookup, unsupportedId, token)).Hops);
        Assert.Equal(
            "UNSUPPORTED_DIRECT_ASSESSMENT",
            unsupported.GetProperty("pathAssessment").GetProperty("status").GetString()
        );

        var pendingId = Guid.CreateVersion7();
        await ReceiveAsync(database, finalObserver, targetRaw, pendingId, at.AddSeconds(6), token);
        await using (var db = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        var pending = await ReadReceptionGraphQLAsync(client, pendingId, token);
        Assert.Equal(
            Option<IResolvedHopManager.ReceptionHops>.None,
            await lookup.ReadReceptionAsync(new(pendingId), token)
        );
        Assert.Equal(pendingId, pending.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("pathAssessment").ValueKind);
        await AssertLegacyPacketVisibilityAsync(database, client, unsupportedId, token);
        Assert.Equal(
            "MeshPacketReceptionNotFoundError",
            (await ReadReceptionGraphQLAsync(client, Guid.NewGuid(), token))
                .GetProperty("__typename")
                .GetString()
        );
        await AssertSnapshotReadBoundaryAsync(
            database,
            client,
            pendingId,
            earlierId,
            earlierJson,
            assessmentCommands,
            token
        );
        // The boundary fixture left a malformed snapshot. A failed explicit repair must
        // roll back without erasing the unchanged stored index of another reception.
        await using (var setup = database.CreateDbContext())
        {
            var before = await setup
                .ResolvedHops.Where(h => h.ReceptionId == earlierId)
                .OrderBy(h => h.Position)
                .Select(h => new
                {
                    h.ReceptionId,
                    h.Position,
                    h.NodeId,
                })
                .ToArrayAsync(token);
            await Assert.ThrowsAsync<JsonException>(() =>
                ResolvedHopProjection.RebuildAsync(setup, token)
            );
            setup.ChangeTracker.Clear();
            Assert.Equal(
                before,
                await setup
                    .ResolvedHops.Where(h => h.ReceptionId == earlierId)
                    .OrderBy(h => h.Position)
                    .Select(h => new
                    {
                        h.ReceptionId,
                        h.Position,
                        h.NodeId,
                    })
                    .ToArrayAsync(token)
            );
            var malformed = await ProjectedAsync(lookup, pendingId, token);
            Assert.True(malformed.Projected);
            Assert.Empty(malformed.Hops);
        }
        var beforeOverBudget = gatewayReads.Count;
        var rejected = await PostGraphqlQueryAsync(
            client,
            "{ meshPacketReceptions(first: 3) { edges { node { pathAssessment { status } } } } }",
            new { },
            token
        );
        Assert.Equal(
            "HC0047",
            Assert
                .Single(rejected.GetProperty("errors").EnumerateArray())
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );
        Assert.Equal(beforeOverBudget, gatewayReads.Count);
        await gateway.StopAsync(token);
    }

    private static async Task<IResolvedHopManager.ReceptionHops> ProjectedAsync(
        IResolvedHopManager lookup,
        Guid receptionId,
        CancellationToken cancellationToken
    ) =>
        (await lookup.ReadReceptionAsync(new(receptionId), cancellationToken)).GetOrElse(() =>
            throw new InvalidOperationException("Missing assessment.")
        );

    private static async Task AssertLegacyReceptionBrowserAsync(
        TestDatabase database,
        HttpClient client,
        Guid id,
        CancellationToken token
    )
    {
        var query = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "fixtures",
                "graphql",
                "reception-browser.graphql"
            ),
            token
        );
        var detail = (await PostAsync("ReceptionDetail", new { id })).GetProperty(
            "meshPacketReceptionById"
        );
        Assert.Equal(id, detail.GetProperty("id").GetGuid());
        Assert.Equal(
            "synthetic.invalid",
            detail.GetProperty("broker").GetProperty("name").GetString()
        );
        Assert.Equal(
            "MeshPacket",
            detail.GetProperty("packet").GetProperty("__typename").GetString()
        );
        Assert.Equal(
            "AdvertPayload",
            detail
                .GetProperty("packet")
                .GetProperty("payload")
                .GetProperty("__typename")
                .GetString()
        );
        var observerId = detail.GetProperty("observer").GetProperty("id").GetGuid();
        var filter = new
        {
            observerIds = new[] { observerId },
            regionCodes = new[] { "TST" },
            packetTypes = new[] { "ADVERT" },
        };

        var page = (await PostAsync("ReceptionPage", new { filter })).GetProperty(
            "meshPacketReceptions"
        );
        var edges = page.GetProperty("edges").EnumerateArray().ToArray();
        Assert.Contains(edges, edge => edge.GetProperty("node").GetProperty("id").GetGuid() == id);
        Assert.All(edges, edge =>
            Assert.Equal(
                observerId,
                edge.GetProperty("node").GetProperty("observer").GetProperty("id").GetGuid()
            )
        );
        var after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var exhausted = (await PostAsync("ReceptionPage", new { filter, after })).GetProperty(
            "meshPacketReceptions"
        );
        Assert.Empty(exhausted.GetProperty("edges").EnumerateArray());
        const string smallPage = """
            query ReceptionPage($after: Cursor) {
              meshPacketReceptions(first: 1, after: $after) {
                edges { node { id } }
                pageInfo { hasNextPage endCursor }
              }
            }
            """;
        var first = (await PostAsync("ReceptionPage", new { }, smallPage)).GetProperty(
            "meshPacketReceptions"
        );
        Assert.True(first.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(
            id,
            Assert
                .Single(first.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid()
        );
        var nextCursor = first.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = (
            await PostAsync("ReceptionPage", new { after = nextCursor }, smallPage)
        ).GetProperty("meshPacketReceptions");
        Assert.NotEqual(
            id,
            Assert
                .Single(second.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid()
        );

        var observers = (await PostAsync("ReceptionObservers", new { })).GetProperty("observers");
        Assert.Contains(observers.GetProperty("edges").EnumerateArray(), edge =>
            edge.GetProperty("node").GetProperty("id").GetGuid() == observerId
        );
        var regions = (await PostAsync("ReceptionRegions", new { })).GetProperty("regions");
        Assert.Equal(
            "TST",
            Assert
                .Single(regions.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("code")
                .GetString()
        );

        await using (var db = database.CreateDbContext())
        {
            db.Regions.AddRange(
                new StoredRegion
                {
                    Id = Guid.NewGuid(),
                    Code = " north ",
                    CountryCode = "LT",
                },
                new StoredRegion
                {
                    Id = Guid.NewGuid(),
                    Code = " west ",
                    CountryCode = "LT",
                }
            );
            await db.SaveChangesAsync(token);
        }
        const string regionPage = """
            query ReceptionRegions($after: Cursor) {
              regions(first: 1, after: $after) {
                edges { node { code } }
                pageInfo { endCursor }
              }
            }
            """;
        var firstRegion = await RegionPageAsync(null);
        var anchor =
            RegionCode(firstRegion) == "TST"
                ? await RegionPageAsync(EndCursor(firstRegion))
                : firstRegion;
        var regionAfter = EndCursor(anchor);
        var nextCode = RegionCode(await RegionPageAsync(regionAfter));
        var anchorCode = RegionCode(anchor);
        Assert.Contains(anchorCode, new[] { " north ", " west " });
        Assert.NotEqual(anchorCode, nextCode);
        await using (var db = database.CreateDbContext())
        {
            Assert.Equal(
                1,
                await db.Regions.Where(row => row.Code == anchorCode).ExecuteDeleteAsync(token)
            );
        }
        Assert.Equal(nextCode, RegionCode(await RegionPageAsync(regionAfter)));

        // A compressible region code can be longer than the signed cursor payload budget.
        var longCode = new string(' ', 7_000) + "long region";
        var longRegionId = Guid.NewGuid();
        await using (var db = database.CreateDbContext())
        {
            db.Regions.Add(
                new StoredRegion
                {
                    Id = longRegionId,
                    Code = longCode,
                    CountryCode = "LT",
                }
            );
            await db.SaveChangesAsync(token);
        }
        const string regionCursors = "{ regions { edges { cursor node { code } } } }";
        using (
            var response = await client.PostAsJsonAsync(
                "/graphql",
                new { query = regionCursors },
                token
            )
        )
        {
            var json = await response.Content.ReadAsStringAsync(token);
            Assert.True(response.IsSuccessStatusCode, json);
            using var result = JsonDocument.Parse(json);
            Assert.False(result.RootElement.TryGetProperty("errors", out _), json);
            var regionEdges = result
                .RootElement.GetProperty("data")
                .GetProperty("regions")
                .GetProperty("edges")
                .EnumerateArray()
                .ToArray();
            var index = Array.FindIndex(regionEdges, edge =>
                edge.GetProperty("node").GetProperty("code").GetString() == longCode
            );
            Assert.InRange(index, 0, regionEdges.Length - 2);
            var longCursor = regionEdges[index].GetProperty("cursor").GetString();
            Assert.Equal(
                regionEdges[index + 1].GetProperty("node").GetProperty("code").GetString(),
                RegionCode(await RegionPageAsync(longCursor))
            );
            await using var db = database.CreateDbContext();
            Assert.Equal(
                1,
                await db
                    .Regions.Where(row => row.Id == longRegionId)
                    .ExecuteUpdateAsync(
                        update => update.SetProperty(row => row.Code, longCode + " changed"),
                        token
                    )
            );
            using var changedRegion = await client.PostAsJsonAsync(
                "/graphql",
                new { query = regionPage, variables = new { after = longCursor } },
                token
            );
            using var invalid = JsonDocument.Parse(
                await changedRegion.Content.ReadAsStringAsync(token)
            );
            Assert.Equal(
                "INVALID_CURSOR",
                invalid
                    .RootElement.GetProperty("errors")[0]
                    .GetProperty("extensions")
                    .GetProperty("code")
                    .GetString()
            );
        }

        async Task<JsonElement> RegionPageAsync(string? after) =>
            (await PostAsync("ReceptionRegions", new { after }, regionPage)).GetProperty("regions");

        static string? EndCursor(JsonElement page) =>
            page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        static string? RegionCode(JsonElement page) =>
            Assert
                .Single(page.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("code")
                .GetString();

        var start = InstantPattern
            .ExtendedIso.Parse(detail.GetProperty("arrivedAt").GetString()!)
            .Value;
        var histogramFilter = new
        {
            filter.observerIds,
            filter.regionCodes,
            filter.packetTypes,
            arrivedFrom = InstantPattern.ExtendedIso.Format(start),
            arrivedTo = InstantPattern.ExtendedIso.Format(start + Duration.FromHours(1)),
        };
        var histogram = (
            await PostAsync("ReceptionHistogram", new { filter = histogramFilter })
        ).GetProperty("meshPacketReceptionHistogram");
        Assert.True(histogram.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(
            1,
            histogram
                .GetProperty("buckets")
                .EnumerateArray()
                .Sum(bucket => bucket.GetProperty("count").GetInt64())
        );
        Assert.Equal(
            "ADVERT",
            Assert
                .Single(
                    histogram
                        .GetProperty("buckets")
                        .EnumerateArray()
                        .SelectMany(bucket => bucket.GetProperty("packetTypes").EnumerateArray())
                )
                .GetProperty("packetType")
                .GetString()
        );
        var refreshCursor = histogram.GetProperty("nextRefreshCursor").GetString();
        Assert.NotNull(refreshCursor);
        var refresh = (await PostAsync("ReceptionHistogram", new { refreshCursor })).GetProperty(
            "meshPacketReceptionHistogram"
        );
        Assert.False(refresh.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(
            histogram.GetProperty("from").GetString(),
            refresh.GetProperty("from").GetString()
        );
        // The legacy client sends the filter again along with the signed refresh cursor.
        // Use 100 distinct UUIDs, 100 packet-type entries, and 1,400 escaped region bytes.
        var largeFilter = new
        {
            observerIds = new[] { observerId }
                .Concat(Enumerable.Range(0, 99).Select(_ => Guid.NewGuid()))
                .ToArray(),
            regionCodes = new[] { "TST", new string('北', 231) + "abcd" },
            packetTypes = Enumerable.Repeat("ANONYMOUS_REQUEST", 99).Append("ADVERT").ToArray(),
            arrivedFrom = InstantPattern.ExtendedIso.Format(start - Duration.Epsilon),
            arrivedTo = InstantPattern.ExtendedIso.Format(
                start + Duration.FromHours(1) + Duration.Epsilon
            ),
        };
        Assert.Equal(1400, JsonSerializer.SerializeToUtf8Bytes(largeFilter.regionCodes).Length);
        var histogramStart = query.IndexOf("query ReceptionHistogram(", StringComparison.Ordinal);
        var histogramEnd = query.IndexOf("query ReceptionObservers(", StringComparison.Ordinal);
        var histogramDocument = query[histogramStart..histogramEnd].TrimEnd();
        var largeSnapshot = (
            await PostAsync("ReceptionHistogram", new { filter = largeFilter }, histogramDocument)
        ).GetProperty("meshPacketReceptionHistogram");
        var largeCursor = largeSnapshot.GetProperty("nextRefreshCursor").GetString();
        Assert.NotNull(largeCursor);
        var largeRefresh = (
            await PostAsync(
                "ReceptionHistogram",
                new { filter = largeFilter, refreshCursor = largeCursor },
                histogramDocument
            )
        ).GetProperty("meshPacketReceptionHistogram");
        Assert.False(largeRefresh.GetProperty("isSnapshot").GetBoolean());

        var afterStoredInstant = histogramFilter with
        {
            arrivedFrom = InstantPattern.ExtendedIso.Format(start + Duration.Epsilon),
        };
        var boundary = (
            await PostAsync("ReceptionHistogram", new { filter = afterStoredInstant })
        ).GetProperty("meshPacketReceptionHistogram");
        Assert.All(boundary.GetProperty("buckets").EnumerateArray(), bucket =>
            Assert.Equal(0, bucket.GetProperty("count").GetInt64())
        );

        using var changed = await client.PostAsJsonAsync(
            "/graphql",
            new
            {
                query,
                operationName = "ReceptionHistogram",
                variables = new { filter = afterStoredInstant, refreshCursor },
            },
            token
        );
        using var rejected = JsonDocument.Parse(await changed.Content.ReadAsStringAsync(token));
        Assert.Equal(
            "INVALID_CURSOR",
            rejected
                .RootElement.GetProperty("errors")[0]
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );

        async Task<JsonElement> PostAsync(
            string operationName,
            object variables,
            string? document = null
        )
        {
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new
                {
                    query = document ?? query,
                    operationName,
                    variables,
                },
                token
            );
            var json = await response.Content.ReadAsStringAsync(token);
            Assert.True(response.IsSuccessStatusCode, json);
            using var result = JsonDocument.Parse(json);
            Assert.False(result.RootElement.TryGetProperty("errors", out _), json);
            return result.RootElement.GetProperty("data").Clone();
        }
    }

    private class ReceptionBrowserClock(Instant now) : IClock
    {
        public Instant GetCurrentInstant() => now;
    }

    private static async Task AssertLegacyPacketVisibilityAsync(
        TestDatabase database,
        HttpClient client,
        Guid id,
        CancellationToken token
    )
    {
        var query = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "fixtures",
                "graphql",
                "reception-browser.graphql"
            ),
            token
        );
        var messageId = Guid.NewGuid();
        await using var db = database.CreateDbContext();
        var reception = await db
            .MeshPacketReceptions.Include(row => row.Broker)
            .Include(row => row.Packet)
                .ThenInclude(packet => packet!.Content)
            .SingleAsync(row => row.Id == id, token);
        const string endpoint = "ws://synthetic.invalid:8080/mqtt?token=fixture-only";
        reception.Broker.Endpoint = endpoint;
        reception.Broker.Name = endpoint;
        var channel = new Channel
        {
            Id = Guid.NewGuid(),
            Kind = ChannelKind.Hashtag,
            Name = "#fixture",
            Active = true,
            Public = true,
        };
        // Set up a linked message to exercise disclosure independently of the separately tested chat decoder.
        var message = new ChatMessage
        {
            Id = messageId,
            Channel = channel,
            Text = "not exposed",
            SentAt = SystemClock.Instance.GetCurrentInstant(),
        };
        reception.Packet!.Content.ChatMessage = message;
        await db.SaveChangesAsync(token);

        var visible = await ReadAsync();
        Assert.Equal(messageId, visible.GetGuid());
        await AssertSharedVisibilityAsync(messageId);
        channel.Public = false;
        await db.SaveChangesAsync(token);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync()).ValueKind);
        await AssertSharedVisibilityAsync(null);
        channel.Public = true;
        channel.Active = false;
        await db.SaveChangesAsync(token);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync()).ValueKind);
        await AssertSharedVisibilityAsync(null);

        async Task AssertSharedVisibilityAsync(Guid? expected)
        {
            const string sharedQuery = """
                query ($id: ID!, $packetId: ID!) {
                  meshPacketPayloadById(id: $id) { ... on MeshPacketPayload {
                    decodedPayload { ... on DecodedGroupTextPayload { channelHash } }
                    firstPacket { payload { ... on GroupTextPayload { chatMessage { id } } } }
                    packets(first: 1) {
                      edges { node { payload { ... on GroupTextPayload { chatMessage { id } } } } }
                    }
                  } }
                  meshPacketById(id: $packetId) { ... on MeshPacket {
                    payload { ... on GroupTextPayload { chatMessage { id } } }
                  } }
                }
                """;
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new
                {
                    query = sharedQuery,
                    variables = new
                    {
                        id = reception.Packet.ContentId,
                        packetId = reception.Packet.Id,
                    },
                },
                token
            );
            var json = await response.Content.ReadAsStringAsync(token);
            using var result = JsonDocument.Parse(json);
            Assert.False(result.RootElement.TryGetProperty("errors", out _), json);
            Assert.DoesNotContain("not exposed", json);
            var payload = result
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketPayloadById");
            var packets = new[]
            {
                payload.GetProperty("firstPacket"),
                payload.GetProperty("packets").GetProperty("edges")[0].GetProperty("node"),
                result.RootElement.GetProperty("data").GetProperty("meshPacketById"),
            };
            foreach (var packet in packets)
            {
                var chat = packet.GetProperty("payload").GetProperty("chatMessage");
                Assert.Equal(
                    expected,
                    chat.ValueKind == JsonValueKind.Null
                        ? (Guid?)null
                        : chat.GetProperty("id").GetGuid()
                );
            }
        }

        async Task<JsonElement> ReadAsync()
        {
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new
                {
                    query,
                    operationName = "ReceptionDetail",
                    variables = new { id },
                },
                token
            );
            var json = await response.Content.ReadAsStringAsync(token);
            using var result = JsonDocument.Parse(json);
            Assert.False(result.RootElement.TryGetProperty("errors", out _), json);
            Assert.DoesNotContain("fixture-only", json);
            Assert.DoesNotContain("not exposed", json);
            var row = result.RootElement.GetProperty("data").GetProperty("meshPacketReceptionById");
            Assert.Equal(
                "synthetic.invalid:8080",
                row.GetProperty("broker").GetProperty("name").GetString()
            );
            var chat = row.GetProperty("packet").GetProperty("payload").GetProperty("chatMessage");
            return (chat.ValueKind == JsonValueKind.Null ? chat : chat.GetProperty("id")).Clone();
        }
    }

    private static async Task AssertLocalGraphQLOnlyAsync(
        HttpClient client,
        Guid id,
        CancellationToken token
    )
    {
        var lookup = new
        {
            query = "query ($id: ID!) { meshPacketReceptionById(id: $id) { ... on MeshPacketReception { id } } }",
            variables = new { id },
        };
        using var foreignHost = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(lookup),
        };
        foreignHost.Headers.Host = "foreign.invalid";
        using var foreignHostResult = await client.SendAsync(foreignHost, token);
        Assert.Equal(HttpStatusCode.NotFound, foreignHostResult.StatusCode);

        using var foreignOrigin = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(lookup),
        };
        foreignOrigin.Headers.Add("Origin", "http://foreign.invalid");
        using var foreignOriginResult = await client.SendAsync(foreignOrigin, token);
        Assert.Equal(HttpStatusCode.Forbidden, foreignOriginResult.StatusCode);

        using var localOrigin = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(lookup),
        };
        localOrigin.Headers.Add("Origin", client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        using var localOriginResult = await client.SendAsync(localOrigin, token);
        localOriginResult.EnsureSuccessStatusCode();
        using var localData = JsonDocument.Parse(
            await localOriginResult.Content.ReadAsStringAsync(token)
        );
        Assert.False(
            localData.RootElement.TryGetProperty("errors", out _),
            localData.RootElement.ToString()
        );
        Assert.Equal(
            id,
            localData
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptionById")
                .GetProperty("id")
                .GetGuid()
        );

        using var get = await client.GetAsync("/graphql?query=%7B__typename%7D", token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
    }

    private static async Task AssertSnapshotReadBoundaryAsync(
        TestDatabase database,
        HttpClient client,
        Guid id,
        Guid validId,
        string snapshot,
        ConcurrentQueue<string> assessmentCommands,
        CancellationToken token
    )
    {
        const string pair = """
            query ($id: ID!, $validId: ID!) {
              checked: meshPacketReceptionById(id: $id) { ... on MeshPacketReception { id pathAssessment { status } } }
              valid: meshPacketReceptionById(id: $validId) { ... on MeshPacketReception { pathAssessment { policyVersion } } }
            }
            """;
        var missing = await ReadPairAsync();
        Assert.False(missing.TryGetProperty("errors", out _), missing.ToString());

        const int maximumBytes = 4 * 1024 * 1024;
        // Start from PostgreSQL's canonical text. Multi-byte padding distinguishes bytes
        // from character count; the new key adds the same separators after JSONB ordering.
        var prefix = snapshot[..^1] + ", \"padding\": \"";
        const string suffix = "\"}";
        var paddingBytes = maximumBytes - Encoding.UTF8.GetByteCount(prefix + suffix);
        var padding = new string('é', paddingBytes / 2) + new string('a', paddingBytes % 2);
        await using var db = database.CreateDbContext();
        db.ReceptionPathAssessments.Add(
            new()
            {
                ReceptionId = id,
                AssessedAt = SystemClock.Instance.GetCurrentInstant(),
                PolicyVersion = "test-size-limit",
                Result = prefix + padding + suffix,
            }
        );
        await db.SaveChangesAsync(token);
        assessmentCommands.Clear();
        var atLimit = await PostGraphqlQueryAsync(
            client,
            """
            query ($id: ID!) {
              meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                a: pathAssessment { policyVersion }
                b: pathAssessment { status }
              } }
            }
            """,
            new { id },
            token
        );
        Assert.False(atLimit.TryGetProperty("errors", out _), atLimit.ToString());
        Assert.Single(assessmentCommands);
        var reception = atLimit.GetProperty("data").GetProperty("meshPacketReceptionById");
        Assert.Equal(
            "test-size-limit",
            reception.GetProperty("a").GetProperty("policyVersion").GetString()
        );
        Assert.Equal("RESOLVED", reception.GetProperty("b").GetProperty("status").GetString());

        // Test-only mutation of the same fixture to check the first rejected byte size.
        await ReplaceSnapshotAsync(prefix + padding + "a" + suffix);
        var oversized = await ReadPairAsync();
        var error = Assert.Single(oversized.GetProperty("errors").EnumerateArray());
        Assert.Equal(
            "PATH_ASSESSMENT_TOO_LARGE",
            error.GetProperty("extensions").GetProperty("code").GetString()
        );
        Assert.Equal(
            new[] { "checked", "pathAssessment" },
            error.GetProperty("path").EnumerateArray().Select(item => item.GetString())
        );

        await ReplaceSnapshotAsync("{}");
        var invalid = await ReadPairAsync();
        var invalidError = Assert.Single(invalid.GetProperty("errors").EnumerateArray());
        Assert.Equal("Unexpected Execution Error", invalidError.GetProperty("message").GetString());
        Assert.Equal(
            new[] { "checked", "pathAssessment" },
            invalidError.GetProperty("path").EnumerateArray().Select(item => item.GetString())
        );

        Task<int> ReplaceSnapshotAsync(string json) =>
            db
                .ReceptionPathAssessments.Where(row => row.ReceptionId == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Result, json), token);

        async Task<JsonElement> ReadPairAsync()
        {
            assessmentCommands.Clear();
            var result = await PostGraphqlQueryAsync(client, pair, new { id, validId }, token);
            var sql = Assert.Single(assessmentCommands);
            Assert.Contains("octet_length", sql, StringComparison.Ordinal);
            var data = result.GetProperty("data");
            var checkedReception = data.GetProperty("checked");
            Assert.Equal(id, checkedReception.GetProperty("id").GetGuid());
            Assert.Equal(
                JsonValueKind.Null,
                checkedReception.GetProperty("pathAssessment").ValueKind
            );
            Assert.Equal(
                "neighbours-reception-v2-min1",
                data.GetProperty("valid")
                    .GetProperty("pathAssessment")
                    .GetProperty("policyVersion")
                    .GetString()
            );
            return result;
        }
    }

    private static async Task<JsonElement> ReadReceptionGraphQLAsync(
        HttpClient client,
        Guid id,
        CancellationToken token
    )
    {
        using var response = await client.PostAsJsonAsync(
            "/graphql",
            new
            {
                query = """
                query ($id: ID!) {
                  meshPacketReceptionById(id: $id) {
                    __typename
                    ... on MeshPacketReception {
                      id packetId arrivedAt heardAt
                      pathAssessment { assessedAt policyVersion status hops {
                        prefix selectedCandidate { publicKey supportCount }
                      } }
                    }
                  }
                }
                """,
                variables = new { id },
            },
            token
        );
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        return result
            .RootElement.GetProperty("data")
            .GetProperty("meshPacketReceptionById")
            .Clone();
    }

    [PathPgmqTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Flood_path_widths_one_through_three_are_snapshotted(int width)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var raw = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.GroupText,
                [1, 2],
                new byte[width],
                width
            )
        );
        var receptionId = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            DateTimeOffset.UtcNow,
            token
        );
        using var result = await ReadAssessmentAsync(database, receptionId, token);
        Assert.Equal("FloodHistory", result.RootElement.GetProperty("PathKind").GetString());
        Assert.Equal(
            width == 1 ? "PolicyExcluded" : "Unresolved",
            result.RootElement.GetProperty("Status").GetString()
        );
        var hop = Assert.Single(result.RootElement.GetProperty("Hops").EnumerateArray().ToArray());
        Assert.Equal(width, hop.GetProperty("Width").GetInt32());
        Assert.Equal(new string('0', width * 2), hop.GetProperty("Prefix").GetString());
        Assert.Equal(
            width == 1 ? "PolicyExcluded" : "Unknown",
            hop.GetProperty("Outcome").GetString()
        );
        Assert.Empty(hop.GetProperty("Candidates").EnumerateArray());
        // Catalogue, identity policies and aggregate neighbour support share one read.
        Assert.Equal(width == 1 ? 0 : 1, database.KnowledgeReads.Count);
        if (width == 1 && Environment.GetEnvironmentVariable("PULSAS_PATH_WEB_SMOKE") == "1")
        {
            await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
            await StartLiveGatewayAsync(gateway, token);
            await RunWebSmokeAsync(
                gateway.Urls.Single(),
                "path-live-smoke.mjs",
                receptionId,
                token
            );
            await gateway.StopAsync(token);
        }
    }

    private static async Task RunWebSmokeAsync(
        string gatewayUrl,
        string script,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Pulsas.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        using var browser = Process.Start(
            new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root.FullName, "projects/Web"),
                ArgumentList = { $"tests/{script}", gatewayUrl.TrimEnd('/'), id.ToString() },
                RedirectStandardError = true,
                UseShellExecute = false,
            }
        )!;
        var errors = browser.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await browser.WaitForExitAsync(cancellationToken);
        }
        finally
        {
            if (!browser.HasExited)
            {
                browser.Kill(entireProcessTree: true);
                await browser.WaitForExitAsync(CancellationToken.None);
            }
        }
        Assert.True(browser.ExitCode == 0, await errors);
    }

    [PathPgmqTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Packet_owns_prefix_array_and_width_for_branches_zero_and_loops(int width)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var common = Enumerable.Repeat((byte)0x5a, width).ToArray();
        var firstBranch = Enumerable.Repeat((byte)0x11, width).ToArray();
        var secondBranch = Enumerable.Repeat((byte)0x22, width).ToArray();
        byte[] firstPath = [.. common, .. firstBranch];
        byte[] secondPath = [.. common, .. secondBranch];
        byte[] loopPath = [.. common, .. new byte[width], .. common];
        byte[] reversePath = [.. firstBranch, .. common];
        var sharedPayload = new byte[] { 0x51, 0x52 };

        async Task<(Guid Id, Guid PacketId, short Width, string[]? Prefixes)> ReceiveAsync(
            byte[] path
        )
        {
            var id = await ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.Flood,
                        PacketType.GroupText,
                        sharedPayload,
                        path,
                        width
                    )
                ),
                DateTimeOffset.UtcNow,
                token
            );
            await using var check = database.CreateDbContext();
            var packet = await check
                .MeshPacketReceptions.Where(row => row.Id == id)
                .Select(row => new
                {
                    row.PacketId,
                    row.Packet!.PathPrefixWidth,
                    row.Packet.PathPrefixes,
                })
                .SingleAsync(token);
            return (id, packet.PacketId!.Value, packet.PathPrefixWidth, packet.PathPrefixes);
        }

        var first = await ReceiveAsync(firstPath);
        var second = await ReceiveAsync(secondPath);
        var loop = await ReceiveAsync(loopPath);
        var reverse = await ReceiveAsync(reversePath);
        var hex = new Func<byte[], string>(bytes => Convert.ToHexStringLower(bytes));

        // The packet keeps the wire prefixes and width; identical ancestry is not merged
        // into a shared step and a repeated route stays a distinct prefix array.
        Assert.Equal((short)width, first.Width);
        Assert.Equal(new[] { hex(common), hex(firstBranch) }, first.Prefixes);
        Assert.Equal((short)width, second.Width);
        Assert.Equal(new[] { hex(common), hex(secondBranch) }, second.Prefixes);
        var shared = Assert.Single(
            new[] { first.Prefixes![0], second.Prefixes![0], loop.Prefixes![0] }.Distinct()
        );
        Assert.Equal(hex(common), shared);
        Assert.NotEqual(first.Prefixes[1], second.Prefixes[1]);
        // A zero-byte prefix and a repeated prefix stay in the packet array unchanged.
        Assert.Equal(new[] { hex(common), new string('0', width * 2), hex(common) }, loop.Prefixes);
        Assert.Equal(loop.Prefixes[0], loop.Prefixes[2]);
        // The same prefix bytes at different ancestry positions are not an ancestor link.
        Assert.Equal(new[] { hex(firstBranch), hex(common) }, reverse.Prefixes);
        Assert.Equal(first.Prefixes[1], reverse.Prefixes![0]);

        // The read reconstructs those packet values for the stored hop outcomes.
        using var assessed = await ReadAssessmentAsync(database, loop.Id, token);
        var hops = assessed.RootElement.GetProperty("Hops").EnumerateArray().ToArray();
        Assert.Equal(3, hops.Length);
        Assert.All(hops, hop => Assert.Equal(width, hop.GetProperty("Width").GetInt32()));
        Assert.Equal(
            loop.Prefixes,
            hops.Select(hop => hop.GetProperty("Prefix").GetString()).ToArray()
        );
    }

    [PathPgmqTheory]
    [InlineData(
        RouteType.Direct,
        PacketType.GroupText,
        "UnsupportedDirectAssessment",
        "DirectRemainingRoute"
    )]
    [InlineData(
        RouteType.TransportDirect,
        PacketType.GroupText,
        "UnsupportedDirectAssessment",
        "DirectRemainingRoute"
    )]
    [InlineData(RouteType.Flood, PacketType.Trace, "UnsupportedTraceAssessment", "TraceProgress")]
    [InlineData(RouteType.Direct, PacketType.Trace, "UnsupportedTraceAssessment", "TraceProgress")]
    [InlineData(RouteType.TransportFlood, PacketType.Path, "Empty", "FloodHistory")]
    public async Task Unsupported_direct_and_trace_packets_are_explicitly_snapshotted(
        RouteType route,
        PacketType type,
        string expectedStatus,
        string expectedKind
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        byte[] transportCodes = route is RouteType.TransportFlood or RouteType.TransportDirect
            ? [1, 2, 3, 4]
            : [];
        var raw = PacketCodec.Encode(
            PacketCodec.Create(route, type, [1, 2, 3], transportCodes: transportCodes)
        );
        var receptionId = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            DateTimeOffset.UtcNow,
            token
        );
        using var result = await ReadAssessmentAsync(database, receptionId, token);
        Assert.Equal(expectedStatus, result.RootElement.GetProperty("Status").GetString());
        Assert.Equal(expectedKind, result.RootElement.GetProperty("PathKind").GetString());
        Assert.Empty(result.RootElement.GetProperty("Hops").EnumerateArray());
        Assert.Empty(database.KnowledgeReads.Commands);
    }

    [PgmqFact]
    public async Task Evidence_waiting_ahead_in_content_queue_is_not_used_until_its_assessment_commits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var candidate = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        using var catalogueObserver = AdvertSigningKey.Generate();
        await ReceiveAndProcessAsync(
            database,
            catalogueObserver,
            SignedAdvert(candidate, at),
            at,
            token
        );

        await using var db = database.CreateDbContext();
        var processor = CreateProcessor(database, db);
        var targetId = Guid.CreateVersion7();
        var targetRaw = PacketWithDistinctPayloadPath([candidate.PublicKey[0]]);
        await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
            new(
                targetId,
                [
                    .. ObserverReports.Packet(
                        new(Convert.ToHexStringLower(observer.PublicKey.AsSpan()), "obs"),
                        Convert.ToHexStringLower(targetRaw),
                        at.AddSeconds(1)
                    ),
                ],
                $"meshcore/TST/{Convert.ToHexStringLower(observer.PublicKey.AsSpan())}/packets",
                "ws://synthetic.invalid/mqtt",
                at.AddSeconds(1)
            ),
            token
        );
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));

        var supportId = Guid.CreateVersion7();
        await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
            new(
                supportId,
                [
                    .. ObserverReports.Packet(
                        new(Convert.ToHexStringLower(observer.PublicKey.AsSpan()), "obs"),
                        Convert.ToHexStringLower(SignedAdvert(candidate, at.AddSeconds(2))),
                        at
                    ),
                ],
                $"meshcore/TST/{Convert.ToHexStringLower(observer.PublicKey.AsSpan())}/packets",
                "ws://synthetic.invalid/mqtt",
                at
            ),
            token
        );
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));

        // The evidence-producing ADVERT is queued behind the target's content work.
        await using var queueSource = NpgsqlDataSource.Create(database.ConnectionString);
        var queue = new NpgmqClient(queueSource);
        var targetHead = await queue.ReadGroupedHeadAsync<string>(
            database.Options.ContentQueue,
            0,
            1,
            token
        );
        Assert.NotEmpty(targetHead);
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        using (var target = await ReadAssessmentAsync(database, targetId, token))
        {
            var candidateResults = Assert
                .Single(target.RootElement.GetProperty("Hops").EnumerateArray().ToArray())
                .GetProperty("Candidates")
                .EnumerateArray()
                .ToArray();
            var candidateResult = Assert.Single(candidateResults, item =>
                item.GetProperty("PublicKey").GetString()
                == Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
            );
            Assert.Equal("Weak", candidateResult.GetProperty("Confidence").GetString());
        }
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        Assert.True(
            await db.ReceptionPathAssessments.AnyAsync(row => row.ReceptionId == supportId, token)
        );
        var laterId = await ReceiveAndProcessAsync(
            database,
            observer,
            targetRaw,
            at.AddSeconds(3),
            token
        );
        using var later = await ReadAssessmentAsync(database, laterId, token);
        var supported = Assert.Single(
            Assert
                .Single(later.RootElement.GetProperty("Hops").EnumerateArray())
                .GetProperty("Candidates")
                .EnumerateArray()
        );
        Assert.Equal("Strong", supported.GetProperty("Confidence").GetString());
        var support = Assert.Single(supported.GetProperty("Supports").EnumerateArray().ToArray());
        Assert.Equal(
            Convert.ToHexStringLower(candidate.PublicKey.AsSpan()),
            support.GetProperty("FromKey").GetString()
        );
        Assert.Equal(
            Convert.ToHexStringLower(observer.PublicKey.AsSpan()),
            support.GetProperty("ToKey").GetString()
        );
        Assert.Equal("AdvertToObserver", support.GetProperty("Basis").GetString());
        Assert.Equal("Outgoing", support.GetProperty("Side").GetString());
        Assert.Equal(1, support.GetProperty("Count").GetInt32());
    }

    [PgmqFact]
    public async Task Save_failure_retries_then_quarantines_with_safe_reason_and_rolls_back_effects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            SignedAdvert(advertiser, DateTimeOffset.UtcNow),
            receptionId,
            DateTimeOffset.UtcNow,
            token
        );
        var interceptor = new FailAssessmentSave(
            new DbUpdateException("synthetic-sensitive-save-details")
        );
        await using var db = database.CreateDbContext(interceptor);
        var processor = CreateProcessor(database, db);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);

        for (var attempt = 1; attempt <= database.Options.MaximumAttempts; attempt++)
        {
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
            Assert.False(db.ChangeTracker.HasChanges());
            Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
            Assert.Empty(await db.NeighbourObservations.ToArrayAsync(token));
            Assert.Equal(
                observer.PublicKey.ToArray(),
                (await db.MeshNodes.SingleAsync(token)).PublicKey
            );
            var exhausted = attempt == database.Options.MaximumAttempts;
            Assert.Equal(
                exhausted ? 0L : 1L,
                await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
            );
            Assert.Equal(
                exhausted ? 1L : 0L,
                await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
            );
        }

        var queue = new NpgmqClient(source);
        var quarantined = await queue.ReadAsync<QuarantinedReport>(
            database.Options.QuarantineQueue,
            0,
            token
        );
        Assert.NotNull(quarantined);
        Assert.Equal("PathAssessmentSaveFailed", quarantined.Message!.Reason);
        Assert.Equal(database.Options.MaximumAttempts, interceptor.Attempts);
    }

    [PgmqFact]
    public async Task Failure_after_assessment_rolls_back_snapshot_observation_and_queue_archival()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var raw = SignedAdvert(advertiser, DateTimeOffset.UtcNow);
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, raw, receptionId, DateTimeOffset.UtcNow, token);

        await using (var db = database.CreateDbContext())
        {
            var processor = CreateProcessor(database, db, failAfterAssessment: true);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        }
        await using var verified = database.CreateDbContext();
        Assert.Null(
            await verified.PacketContents.Select(row => row.PayloadFacts).SingleAsync(token)
        );
        Assert.False(
            await verified.ReceptionPathAssessments.AnyAsync(
                row => row.ReceptionId == receptionId,
                token
            )
        );
        Assert.False(
            await verified.NeighbourObservations.AnyAsync(
                row => row.SourceReceptionId == receptionId,
                token
            )
        );
        Assert.False(
            await verified.MeshNodes.AnyAsync(
                node => node.PublicKey == advertiser.PublicKey.ToArray(),
                token
            )
        );
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        Assert.Equal(
            1L,
            await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
        );
        Assert.Equal(
            0L,
            await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
        );

        await using var retry = database.CreateDbContext();
        var success = CreateProcessor(database, retry);
        Assert.True(await success.ProcessNextAsync(database.Options.ContentQueue, token));
        Assert.True(
            await retry.ReceptionPathAssessments.AnyAsync(
                row => row.ReceptionId == receptionId,
                token
            )
        );
        Assert.True(
            await retry.NeighbourObservations.AnyAsync(
                row => row.SourceReceptionId == receptionId,
                token
            )
        );
        Assert.False(await success.ProcessNextAsync(database.Options.ContentQueue, token));
        Assert.Single(await retry.ReceptionPathAssessments.ToListAsync(token));
    }

    [PgmqFact]
    public async Task Independent_cancellation_retries_and_quarantines_the_group_head_without_overtaking()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var settings = database.Options;
        settings.MaximumAttempts = 2;
        settings.RetryDelaySeconds = 5;

        using var advertiser = AdvertSigningKey.Generate();
        using var unrelatedAdvertiser = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var raw = SignedAdvert(advertiser, at);
        var headId = Guid.CreateVersion7();
        var nextId = Guid.CreateVersion7();
        var lastId = Guid.CreateVersion7();
        var unrelatedId = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, raw, headId, at, token);
        await ReceiveAsync(database, observer, raw, nextId, at.AddSeconds(1), token);
        await ReceiveAsync(database, observer, raw, lastId, at.AddSeconds(2), token);
        await ReceiveAsync(
            database,
            observer,
            SignedAdvert(unrelatedAdvertiser, at),
            unrelatedId,
            at.AddSeconds(3),
            token
        );
        for (var index = 0; index < 4; index++)
        {
            await using var db = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, db).ProcessNextAsync(settings.IngestionQueue, token)
            );
        }

        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        var head = await ReadContentHeadAsync(source, settings.ContentQueue, token);
        Assert.Equal(0, head.Attempts);
        using var operation = new CancellationTokenSource();
        var queue = new NpgmqClient(source);

        Assert.True(await ProcessContentAsync());
        var retry = await ReadContentHeadAsync(source, settings.ContentQueue, token);
        Assert.Equal((head.Id, 1, true), retry);
        Assert.True(await ProcessContentAsync()); // Unrelated group, behind both same-group items.
        await AssertCommittedAssessmentsAsync([unrelatedId]);
        Assert.False(await ProcessContentAsync()); // Neither same-group follower can overtake.
        Assert.Null(await queue.ReadAsync<QuarantinedReport>(settings.QuarantineQueue, 0, token));

        // Wait for PostgreSQL, not the test runner's clock, to observe lease expiry.
        using (var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))
        {
            while ((await ReadContentHeadAsync(source, settings.ContentQueue, token)).Delayed)
            {
                await poll.WaitForNextTickAsync(token);
            }
        }
        Assert.True(await ProcessContentAsync());
        var failed = await queue.ReadAsync<QuarantinedReport>(settings.QuarantineQueue, 0, token);
        Assert.NotNull(failed);
        Assert.Equal(settings.ContentQueue, failed.Message!.SourceQueue);
        Assert.Equal(head.Id, failed.Message.MessageId);
        Assert.Equal(settings.MaximumAttempts, failed.Message.Attempts);
        Assert.Equal(nameof(OperationCanceledException), failed.Message.Reason);
        Assert.Equal(2L, await CountAsync(source, $"pgmq.a_{settings.ContentQueue}", token));
        await AssertCommittedAssessmentsAsync([unrelatedId]);

        Assert.True(await ProcessContentAsync());
        await AssertCommittedAssessmentsAsync([unrelatedId, nextId]);
        Assert.True(await ProcessContentAsync());
        await AssertCommittedAssessmentsAsync([unrelatedId, nextId, lastId]);
        Assert.False(await ProcessContentAsync());

        async Task<bool> ProcessContentAsync()
        {
            await using var db = database.CreateDbContext();
            return await CreateProcessor(
                    database,
                    db,
                    cancelAfterAssessment: operation,
                    cancelOnlyForReception: headId
                )
                .ProcessNextAsync(settings.ContentQueue, token);
        }

        async Task AssertCommittedAssessmentsAsync(Guid[] expected)
        {
            await using var db = database.CreateDbContext();
            Assert.Equal(
                expected.Order(),
                (
                    await db
                        .ReceptionPathAssessments.Select(row => row.ReceptionId)
                        .ToArrayAsync(token)
                ).Order()
            );
            Assert.False(
                await db.NeighbourObservations.AnyAsync(
                    row => row.SourceReceptionId == headId,
                    token
                )
            );
            if (expected.Length == 1)
            {
                Assert.False(
                    await db.MeshNodes.AnyAsync(
                        node => node.PublicKey == advertiser.PublicKey.ToArray(),
                        token
                    )
                );
            }
        }
    }

    [PgmqFact]
    public async Task Host_cancellation_after_assessment_rolls_back_work_and_the_claim_attempt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            SignedAdvert(advertiser, DateTimeOffset.UtcNow),
            receptionId,
            DateTimeOffset.UtcNow,
            token
        );

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using (var db = database.CreateDbContext())
        {
            var processor = CreateProcessor(database, db, cancelAfterAssessment: cancellation);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                processor.ProcessNextAsync(database.Options.ContentQueue, cancellation.Token)
            );
        }
        await using var verified = database.CreateDbContext();
        Assert.False(
            await verified.ReceptionPathAssessments.AnyAsync(
                row => row.ReceptionId == receptionId,
                token
            )
        );
        Assert.False(
            await verified.NeighbourObservations.AnyAsync(
                row => row.SourceReceptionId == receptionId,
                token
            )
        );
        await using var source = NpgsqlDataSource.Create(database.ConnectionString);
        Assert.Equal(
            1L,
            await CountAsync(source, $"pgmq.q_{database.Options.ContentQueue}", token)
        );
        Assert.Equal(
            0L,
            await CountAsync(source, $"pgmq.a_{database.Options.ContentQueue}", token)
        );
        var head = await ReadContentHeadAsync(source, database.Options.ContentQueue, token);
        Assert.Equal(0, head.Attempts);
        Assert.False(head.Delayed);
        Assert.Equal(
            0L,
            await CountAsync(source, $"pgmq.q_{database.Options.QuarantineQueue}", token)
        );
        Assert.Equal(
            observer.PublicKey.ToArray(),
            (await verified.MeshNodes.SingleAsync(token)).PublicKey
        );
        await using var retry = database.CreateDbContext();
        Assert.True(
            await CreateProcessor(database, retry)
                .ProcessNextAsync(database.Options.ContentQueue, token)
        );
        Assert.Single(await retry.ReceptionPathAssessments.ToArrayAsync(token));
        Assert.Single(await retry.NeighbourObservations.ToArrayAsync(token));
    }

    private static async Task<(long Id, int Attempts, bool Delayed)> ReadContentHeadAsync(
        NpgsqlDataSource source,
        string queueName,
        CancellationToken cancellationToken
    )
    {
        // Inspect the test-owned queue without mutating its read count or visibility.
        await using var command = source.CreateCommand(
            $"SELECT msg_id, read_ct, vt > clock_timestamp() FROM pgmq.q_{queueName} ORDER BY msg_id LIMIT 1"
        );
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        Assert.True(await reader.ReadAsync(cancellationToken));
        return (reader.GetInt64(0), reader.GetInt32(1), reader.GetBoolean(2));
    }

    [PathPgmqTheory]
    [InlineData(0x15, 0xC1, "UnsupportedWidth")]
    [InlineData(0x95, 0x01, "UnsupportedVersion")]
    public async Task Unsupported_width_and_version_are_snapshotted_without_hops(
        byte header,
        byte encodedPathLength,
        string expected
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var raw =
            encodedPathLength == 0xC1
                ? new byte[] { header, encodedPathLength, 0x11, 0x22, 0x33, 0x44, 0x42 }
                : new byte[] { header, encodedPathLength, 0x11, 0x42 };
        var receptionId = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            DateTimeOffset.UtcNow,
            token
        );
        using var result = await ReadAssessmentAsync(database, receptionId, token);
        Assert.Equal(expected, result.RootElement.GetProperty("Status").GetString());
        Assert.Empty(result.RootElement.GetProperty("Hops").EnumerateArray());
        Assert.Empty(database.KnowledgeReads.Commands);
        await using var verified = database.CreateDbContext();
        var packet = await verified.MeshPackets.SingleAsync(token);
        Assert.Equal(raw, packet.RawPacket);
        Assert.Null(packet.PathPrefixes);
        Assert.Empty(await verified.NeighbourObservations.ToArrayAsync(token));
        var now = SystemClock.Instance.GetCurrentInstant();
        var quality = await new PathEvidenceManager(database, database.Policy).ReadQualityAsync(
            new(now - Duration.FromHours(1), now + Duration.FromHours(1), [], [], []),
            token
        );
        Assert.Equal(1, Assert.Single(quality.Widths).Unsupported);
    }

    [PathPgmqTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Collision_keeps_packet_totals_and_full_advert_identity_under_each_policy(
        int minimum
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(minimum);
        await SeedObserverRegionsAsync(database, token, ["VNO"]);
        var fixture = Path.Combine(
            AppContext.BaseDirectory,
            "fixtures",
            "network",
            "collision.json"
        );
        using var generator = NetworkPacketGenerator.Load(NetworkInventory.Load(fixture));
        var adapter = new NetworkReportAdapter(generator.Observers);
        var start = Instant.FromUtc(2026, 11, 18, 10, 0);
        foreach (var id in new[] { "repeater-a", "repeater-b" })
        {
            await SubmitHearingAsync(
                database,
                adapter,
                Assert.Single(generator.Execute(id, start)),
                token
            );
        }
        await using var db = database.CreateDbContext();
        for (var width = 1; width <= 3; width++)
        {
            var hearings = generator.Execute(
                "client",
                start.Plus(Duration.FromMinutes(width)),
                width
            );
            Assert.Equal(2, hearings.Length);
            foreach (var hearing in hearings)
            {
                var id = await SubmitHearingAsync(database, adapter, hearing, token);
                using var result = await ReadAssessmentAsync(database, id, token);
                var hop = Assert.Single(result.RootElement.GetProperty("Hops").EnumerateArray());
                var excluded = width < minimum;
                var credits = (
                    await ProjectedAsync(
                        new ResolvedHopManager(database, database.Policy),
                        id,
                        token
                    )
                ).Hops;
                Assert.Equal(!excluded && width > 1 ? 1 : 0, credits.Length);
                Assert.Equal(
                    excluded ? "PolicyExcluded"
                        : width == 1 ? "Ambiguous"
                        : "Resolved",
                    hop.GetProperty("Outcome").GetString()
                );
                Assert.Equal(
                    excluded ? 0
                        : width == 1 ? 2
                        : 1,
                    hop.GetProperty("Candidates").GetArrayLength()
                );
                Assert.Equal(
                    !excluded,
                    await db
                        .ReceptionPathAssessments.Where(r => r.ReceptionId == id)
                        .Select(r => r.AdmitsNeighbourEvidence)
                        .SingleAsync(token)
                );
            }
            Assert.True(
                await db.MeshNodes.AnyAsync(
                    n => n.Name == "Client" && n.AdvertMetadataTimestamp != null,
                    token
                )
            );
        }
        Assert.Equal(8, await db.MeshPacketReceptions.CountAsync(token));
        Assert.Equal(7, await db.MeshPackets.CountAsync(token));
        Assert.Equal(5, await db.MeshPackets.Select(p => p.ContentId).Distinct().CountAsync(token));
        var evidence = new PathEvidenceManager(database, database.Policy);
        var quality = await evidence.ReadQualityAsync(
            new(start, start + Duration.FromHours(1), [], [], []),
            token
        );
        Assert.Equal(3, quality.Widths.Length);
        foreach (var row in quality.Widths)
        {
            Assert.Equal(row.Width < minimum ? 2 : 0, row.Excluded);
            Assert.Equal(row.Width == 1 && minimum == 1 ? 2 : 0, row.Ambiguous);
            Assert.Equal(row.Width > 1 && row.Width >= minimum ? 2 : 0, row.Resolved);
        }
        if (minimum == 1)
        {
            var collision = Assert.Single(quality.Collisions);
            Assert.Equal(2, collision.Ambiguous);
            Assert.Equal(2, collision.CandidateIds.Length);
            Assert.Equal(collision.CandidateIds.ToArray(), collision.CatalogueIds);
            var before = await evidence.ReadQualityAsync(
                new(start, start + Duration.FromSeconds(1), [], [], []),
                token
            );
            Assert.Equal(0, Assert.Single(before.Collisions).Ambiguous);
            var disabled = await new PathEvidenceManager(database, new(2)).ReadQualityAsync(
                new(start, start + Duration.FromHours(1), [], [], []),
                token
            );
            Assert.Empty(disabled.Collisions);
            Assert.Equal(2, disabled.Widths.Single(w => w.Width == 1).Excluded);
        }
        else
        {
            Assert.Empty(quality.Collisions);
        }
        foreach (
            var id in await db.ResolvedHops.Select(h => h.NodeId).Distinct().ToArrayAsync(token)
        )
        {
            var traffic = (
                await new RepeaterTrafficManager(database, database.Policy).ReadAsync(
                    new(id, start, start + Duration.FromHours(1)),
                    token
                )
            ).GetOrElse(() => throw new InvalidOperationException());
            Assert.Equal(minimum == 3 ? 1 : 2, traffic.Network.AdvertPayloadCount);
            Assert.Equal(traffic.Network.AdvertPayloadCount, traffic.Network.AdvertReceptionCount);
            Assert.Equal(0, traffic.Network.TotalPayloadCount);
        }
    }

    [PathPgmqTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Generated_branching_reports_keep_packet_prefixes_without_leaking_observer_support(
        int minimum
    )
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        database.Policy = new(minimum);
        var fixture = Path.Combine(
            AppContext.BaseDirectory,
            "fixtures",
            "network",
            "branching.json"
        );
        var inventory = NetworkInventory.Load(fixture);
        using var generator = NetworkPacketGenerator.Load(inventory);
        var adapter = new NetworkReportAdapter(generator.Observers);
        await SeedObserverRegionsAsync(
            database,
            token,
            generator.Observers.Select(observer => observer.Configuration.Region).Distinct()
        );

        // Catalogue identities through a synthetic observation point without learning any
        // repeater-to-repeater or repeater-to-real-observer links.
        var helperConfiguration = inventory.Nodes.Single(node => node.Id == "O2").Observer;
        using var metadata = NetworkPacketGenerator.Load(
            inventory with
            {
                Nodes =
                [
                    .. inventory.Nodes.Select(node =>
                        node.Id switch
                        {
                            "helper" => node with { Observer = helperConfiguration },
                            _ => node with { Neighbours = [new("helper", 1)] },
                        }
                    ),
                ],
            }
        );
        var metadataAdapter = new NetworkReportAdapter(metadata.Observers);
        foreach (var id in new[] { "A2", "A3", "A4", "A5" })
        {
            var hearing = Assert.Single(metadata.Execute(id, Instant.FromUtc(2026, 11, 18, 10, 0)));
            await SubmitHearingAsync(database, metadataAdapter, hearing, token);
        }

        var direct = Assert.Single(
            generator.Execute("A2", Instant.FromUtc(2026, 11, 18, 10, 1)),
            hearing => hearing.ObserverId == "O2"
        );
        await SubmitHearingAsync(database, adapter, direct, token);

        var probes = new Dictionary<string, Guid>();
        var probePathCounts = new Dictionary<Guid, int>();
        var probePacketIds = new Dictionary<Guid, Guid>();
        var probeWidths = new Dictionary<Guid, int>();
        var probePrefixes = new Dictionary<Guid, string[]>();
        foreach (var width in new[] { 1, 2, 3 })
        {
            foreach (
                var hearing in generator.Execute(
                    "client",
                    Instant.FromUtc(2026, 11, 18, 10, 2 + width),
                    width
                )
            )
            {
                var id = await SubmitHearingAsync(database, adapter, hearing, token);
                probes[
                    $"{width}:{hearing.ObserverId}:{Convert.ToHexStringLower(hearing.Raw.AsSpan())}"
                ] = id;
                Assert.True(PacketCodec.TryDecode(hearing.Raw.AsSpan(), out var packet));
                probePathCounts[id] = packet.PathCount;
                probeWidths[id] = packet.PathWidth;
                probePrefixes[id] = Enumerable
                    .Range(0, packet.PathCount)
                    .Select(index =>
                        Convert.ToHexStringLower(
                            packet.Path.AsSpan(index * packet.PathWidth, packet.PathWidth)
                        )
                    )
                    .ToArray();
                await using var identityDb = database.CreateDbContext();
                probePacketIds[id] = await identityDb
                    .MeshPacketReceptions.Where(row => row.Id == id)
                    .Select(row => row.PacketId!.Value)
                    .SingleAsync(token);
            }
        }

        var lookup = new ResolvedHopManager(database, database.Policy);
        var credits = new List<IResolvedHopManager.Hop>();
        foreach (var (probe, receptionId) in probes)
        {
            var projected = await ProjectedAsync(lookup, receptionId, token);
            Assert.True(projected.Projected);
            var credited = probe.Split(':')[1] == "O2" && int.Parse(probe.Split(':')[0]) >= minimum;
            if (credited)
            {
                var credit = Assert.Single(projected.Hops);
                Assert.Equal(probePacketIds[receptionId], credit.PacketId);
                Assert.Equal(probePathCounts[receptionId] - 1, credit.Position);
                credits.Add(credit);
            }
            else
            {
                Assert.Empty(projected.Hops);
            }
            using var assessment = await ReadAssessmentAsync(database, receptionId, token);
            var hops = assessment.RootElement.GetProperty("Hops").EnumerateArray().ToArray();
            Assert.Equal(probePathCounts[receptionId], hops.Length);
            if (hops[0].GetProperty("Width").GetInt32() < minimum)
            {
                Assert.All(hops, hop =>
                {
                    Assert.Equal("PolicyExcluded", hop.GetProperty("Outcome").GetString());
                    Assert.Empty(hop.GetProperty("Candidates").EnumerateArray());
                });
                continue;
            }
            Assert.Empty(hops[0].GetProperty("Candidates").EnumerateArray()); // A1 is not catalogued.
            for (var position = 1; position < hops.Length; position++)
            {
                var candidates = hops[position]
                    .GetProperty("Candidates")
                    .EnumerateArray()
                    .ToArray();
                Assert.Single(candidates);
                var directO2Support = probe.Split(':')[1] == "O2" && position == hops.Length - 1;
                Assert.All(candidates, candidate =>
                {
                    Assert.Equal(
                        directO2Support ? "Strong" : "Weak",
                        candidate.GetProperty("Confidence").GetString()
                    );
                    Assert.Equal(directO2Support, candidate.GetProperty("Selected").GetBoolean());
                });
            }
        }

        await using var verified = database.CreateDbContext();
        var nodeId = Assert.Single(credits.Select(h => h.NodeId).Distinct());
        var watch = Stopwatch.StartNew();
        var page = await lookup.ReadRepeaterAsync(new(nodeId, 1), token);
        var first = Assert.Single(page);
        var rest = await lookup.ReadRepeaterAsync(
            new(
                nodeId,
                10,
                Option.Some(new IResolvedHopManager.Cursor(first.ReceptionId, first.Position))
            ),
            token
        );
        output.WriteLine(
            $"Branching minimum {minimum}: {1 + rest.Length} hops, two indexed pages in {watch.Elapsed.TotalMilliseconds:F2} ms."
        );
        Assert.Equal(credits.OrderBy(h => h.ReceptionId), page.Concat(rest));
        var start = Instant.FromUtc(2026, 11, 18, 10, 0);
        var traffic = (
            await new RepeaterTrafficManager(database, database.Policy).ReadAsync(
                new(nodeId, start, start + Duration.FromHours(1)),
                token
            )
        ).GetOrElse(() => throw new InvalidOperationException());
        Assert.Equal(credits.Count, traffic.Network.AdvertReceptionCount);
        Assert.Equal(credits.Count, traffic.Network.LastHopCount);
        Assert.Equal(0, traffic.Network.FirstHopCount);
        Assert.Equal(credits.Count, traffic.Network.AdvertWirePacketCount);
        var evidence = new PathEvidenceManager(database, database.Policy);
        var neighbours = await evidence.ReadNeighboursAsync(
            new(nodeId, start, start + Duration.FromHours(1)),
            token
        );
        Assert.DoesNotContain(neighbours, n =>
            n.Evidence == IPathEvidenceManager.Evidence.ConsecutiveHops
        );
        var quality = await evidence.ReadQualityAsync(
            new(start, start + Duration.FromHours(1), [], [], []),
            token
        );
        Assert.Equal(credits.Count, quality.Widths.Sum(w => w.Resolved));
        Assert.Equal(
            probePathCounts.Values.Sum(),
            quality.Widths.Sum(w =>
                w.Resolved + w.Unknown + w.Ambiguous + w.Unresolved + w.Excluded
            )
        );
        Assert.Equal(
            credits.Select(h => h.ContentId).Distinct().Count(),
            traffic.Network.AdvertPayloadCount
        );
        if (minimum == 1)
        {
            await verified
                .ReceptionPathAssessments.Where(a => a.ReceptionId == first.ReceptionId)
                .ExecuteDeleteAsync(token);
            Assert.Equal(
                rest.ToArray(),
                (await lookup.ReadRepeaterAsync(new(nodeId, 10), token)).ToArray()
            );
            var old = await verified
                .MeshNodes.AsNoTracking()
                .SingleAsync(n => n.Id == nodeId, token);
            await verified
                .NeighbourObservations.Where(o => o.AdvertiserNodeId == nodeId)
                .ExecuteDeleteAsync(token);
            Assert.Equal(
                1,
                await verified.MeshNodes.Where(n => n.Id == nodeId).ExecuteDeleteAsync(token)
            );
            Assert.Empty(await lookup.ReadRepeaterAsync(new(nodeId, 10), token));
            old.Id = Guid.CreateVersion7();
            verified.MeshNodes.Add(old);
            await verified.SaveChangesAsync(token);
            await ResolvedHopProjection.RebuildAsync(verified, token);
            Assert.Empty(await lookup.ReadRepeaterAsync(new(old.Id, 10), token));
            Assert.Empty(await lookup.ReadRepeaterAsync(new(nodeId, 10), token));
        }
        var probeIds = probePacketIds.Values.ToArray();
        var packets = await verified
            .MeshPackets.Where(packet => probeIds.Contains(packet.Id))
            .ToArrayAsync(token);
        Assert.Equal(9, packets.Length);
        var byPacket = probePacketIds.ToDictionary(pair => pair.Value, pair => pair.Key);
        foreach (var packet in packets)
        {
            var receptionId = byPacket[packet.Id];
            Assert.Equal((short)probeWidths[receptionId], packet.PathPrefixWidth);
            Assert.Equal(probePrefixes[receptionId], packet.PathPrefixes);
        }
        var contentGroups = packets.GroupBy(packet => packet.ContentId).ToArray();
        Assert.Equal(3, contentGroups.Length);
        foreach (var group in contentGroups)
        {
            Assert.Equal(3, group.Select(packet => packet.Id).Distinct().Count());
            var occurrences = group
                .SelectMany(packet =>
                    packet.PathPrefixes!.Select(
                        (prefix, position) =>
                            new
                            {
                                packet.Id,
                                Position = position,
                                Prefix = prefix,
                            }
                    )
                )
                .ToArray();
            Assert.Equal(10, occurrences.Length);
            Assert.Equal(
                new[] { 2, 4, 4 },
                occurrences.GroupBy(item => item.Id).Select(rows => rows.Count()).Order()
            );
            Assert.Equal(
                5,
                occurrences.Select(item => (item.Position, item.Prefix)).Distinct().Count()
            );
            foreach (var position in new[] { 0, 1, 2 })
            {
                var atPosition = occurrences.Where(item => item.Position == position).ToArray();
                Assert.Equal(position == 2 ? 2 : 3, atPosition.Length);
                Assert.Single(atPosition.Select(item => item.Prefix).Distinct());
            }
            var tails = occurrences.Where(item => item.Position == 3).ToArray();
            Assert.Equal(2, tails.Length);
            Assert.Equal(2, tails.Select(item => item.Prefix).Distinct().Count());
            // Both branches share the same position-two ancestry on the packet paths.
            var shared = Assert.Single(
                occurrences.Where(item => item.Position == 2).Select(item => item.Prefix).Distinct()
            );
            Assert.All(tails, tail =>
                Assert.Equal(
                    shared,
                    occurrences.Single(item => item.Id == tail.Id && item.Position == 2).Prefix
                )
            );
        }
    }

    private static async Task<Guid> SubmitHearingAsync(
        TestDatabase database,
        NetworkReportAdapter adapter,
        ObserverHearing hearing,
        CancellationToken token
    )
    {
        var receptionId = Guid.CreateVersion7();
        var arrivedAt = hearing.HeardAt.ToDateTimeOffset().AddSeconds(1);
        await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
            adapter.ToInput(hearing, arrivedAt, receptionId),
            token
        );
        await using var db = database.CreateDbContext();
        var processor = CreateProcessor(database, db);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        return receptionId;
    }

    private static async Task SeedObserverRegionsAsync(
        TestDatabase database,
        CancellationToken token,
        IEnumerable<string> regions
    )
    {
        await using var db = database.CreateDbContext();
        foreach (var region in regions)
        {
            db.Regions.Add(
                new StoredRegion
                {
                    Id = Guid.CreateVersion7(),
                    Code = region,
                    CountryCode = "LT",
                }
            );
        }
        await db.SaveChangesAsync(token);
    }

    private static byte[] SignedAdvert(
        AdvertSigningKey key,
        DateTimeOffset at,
        NodeRole role = NodeRole.Repeater
    ) =>
        AdvertAppDataCodec
            .Encode(new(role, Name: "synthetic"))
            .SelectLeft(error => error.ToString())
            .Select(appData =>
                AdvertCodec.CreateSigned(key, checked((uint)at.ToUnixTimeSeconds()), appData)
            )
            .SelectMany(advert => AdvertCodec.Encode(advert).SelectLeft(error => error.ToString()))
            .Select(payload =>
                PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload))
            )
            .Match(
                left: error => throw new InvalidOperationException(error),
                right: bytes => bytes
            );

    private static AdvertSigningKey GenerateWithPrefix(byte prefix)
    {
        while (true)
        {
            var key = AdvertSigningKey.Generate();
            if (key.PublicKey[0] == prefix)
            {
                return key;
            }
            key.Dispose();
        }
    }

    private static AdvertSigningKey GenerateWithPrefixExcludingSecond(byte first, byte second)
    {
        while (true)
        {
            var key = AdvertSigningKey.Generate();
            if (key.PublicKey[0] == first && key.PublicKey[1] != second)
            {
                return key;
            }
            key.Dispose();
        }
    }

    private static AdvertSigningKey GenerateExcludingPrefix(params byte[] prefixes)
    {
        while (true)
        {
            var key = AdvertSigningKey.Generate();
            if (!prefixes.Contains(key.PublicKey[0]))
            {
                return key;
            }
            key.Dispose();
        }
    }

    private static byte[] SignedAdvertWithFirstHop(
        AdvertSigningKey key,
        DateTimeOffset at,
        byte[] path
    )
    {
        var packet = SignedAdvert(key, at);
        Assert.True(PacketCodec.TryDecode(packet, out var decoded));
        return PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.Advert,
                decoded.Payload.AsSpan(),
                path,
                1
            )
        );
    }

    private static byte[] SignedAdvertWithWideFirstHop(
        AdvertSigningKey key,
        DateTimeOffset at,
        byte[] path
    )
    {
        var packet = SignedAdvert(key, at);
        Assert.True(PacketCodec.TryDecode(packet, out var decoded));
        return PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.Advert,
                decoded.Payload.AsSpan(),
                path,
                path.Length
            )
        );
    }

    private static byte[] PacketWithDistinctPayloadPath(byte[] path) =>
        PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.GroupText,
                Guid.NewGuid().ToByteArray(),
                path,
                1
            )
        );

    private static async Task SeedRegionAsync(TestDatabase database, CancellationToken token)
    {
        await using var db = database.CreateDbContext();
        db.Regions.Add(
            new StoredRegion
            {
                Id = Guid.CreateVersion7(),
                Code = "TST",
                CountryCode = "LT",
            }
        );
        await db.SaveChangesAsync(token);
    }

    private static async Task<Guid> ReceiveAndProcessAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        byte[] raw,
        DateTimeOffset at,
        CancellationToken token,
        bool observerOverride = false,
        int? rssi = -75,
        double? snr = 8.5
    )
    {
        var receptionId = Guid.CreateVersion7();
        var observerKey = observerOverride ? AdvertSigningKey.Generate() : null;
        try
        {
            var key = observerKey ?? observer;
            var hex = Convert.ToHexStringLower(key.PublicKey.AsSpan());
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    receptionId,
                    [
                        .. ObserverReports.Packet(
                            new(hex, "synthetic"),
                            Convert.ToHexStringLower(raw),
                            at,
                            rssi,
                            snr
                        ),
                    ],
                    $"meshcore/TST/{hex}/packets",
                    "ws://synthetic.invalid/mqtt",
                    at
                ),
                token
            );
            await using var db = database.CreateDbContext();
            var processor = CreateProcessor(database, db);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
            return receptionId;
        }
        finally
        {
            observerKey?.Dispose();
        }
    }

    private static ReportQueueProcessor CreateProcessor(
        TestDatabase database,
        TrackingDbContext db,
        bool failAfterAssessment = false,
        CancellationTokenSource? cancelAfterAssessment = null,
        Guid? cancelOnlyForReception = null,
        IGroupTextManager? chat = null,
        IPacketPayloadManager? payloads = null
    ) =>
        new(
            db,
            new ReportIngestionManager(db, SystemClock.Instance),
            new AdvertNodeManager(db, SystemClock.Instance),
            chat ?? new GroupTextManager(db, [], SystemClock.Instance),
            Options.Create(database.Options),
            NullLogger<ReportQueueProcessor>.Instance,
            cancelAfterAssessment is not null
                    ? new CancelAfterAssessment(
                        new PathAssessmentManager(db, SystemClock.Instance, database.Policy),
                        cancelAfterAssessment,
                        cancelOnlyForReception
                    )
                : failAfterAssessment
                    ? new FailingAfterAssessment(
                        new PathAssessmentManager(db, SystemClock.Instance, database.Policy)
                    )
                : new PathAssessmentManager(db, SystemClock.Instance, database.Policy),
            payloads ?? new PacketPayloadManager(SystemClock.Instance),
            new ObserverStatusManager(db, SystemClock.Instance)
        );

    private static async Task ReceiveAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        byte[] raw,
        Guid receptionId,
        DateTimeOffset at,
        CancellationToken token
    )
    {
        var hex = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
            new(
                receptionId,
                [
                    .. ObserverReports.Packet(
                        new(hex, "synthetic"),
                        Convert.ToHexStringLower(raw),
                        at
                    ),
                ],
                $"meshcore/TST/{hex}/packets",
                "ws://synthetic.invalid/mqtt",
                at
            ),
            token
        );
    }

    private class FailingAfterAssessment(IPathAssessmentManager inner) : IPathAssessmentManager
    {
        public async Task<
            Either<IPathAssessmentManager.AssessReceptionError, Unit>
        > AssessReceptionAsync(
            IPathAssessmentManager.AssessReceptionInput input,
            CancellationToken cancellationToken
        )
        {
            await inner.AssessReceptionAsync(input, cancellationToken);
            throw new InvalidOperationException("fail after assessment write");
        }
    }

    private class CancelAfterAssessment(
        IPathAssessmentManager inner,
        CancellationTokenSource cancellation,
        Guid? onlyReception
    ) : IPathAssessmentManager
    {
        public async Task<
            Either<IPathAssessmentManager.AssessReceptionError, Unit>
        > AssessReceptionAsync(
            IPathAssessmentManager.AssessReceptionInput input,
            CancellationToken cancellationToken
        )
        {
            var result = await inner.AssessReceptionAsync(input, cancellationToken);
            if (onlyReception is null || input.ReceptionId == onlyReception)
            {
                Assert.True(result.Match(left: _ => false, right: _ => true));
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            return result;
        }
    }

    private static readonly JsonSerializerOptions AssessmentJson = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    // Assertions use the real bounded read, so hop order, width and prefixes come
    // from the packet rather than a test-only decode of the stored snapshot.
    private static async Task<JsonDocument> ReadAssessmentAsync(
        TestDatabase database,
        Guid receptionId,
        CancellationToken token
    )
    {
        var outcome = (
            await new ReceptionReadManager(database, database.Policy).ReadPathAssessmentsAsync(
                [receptionId],
                token
            )
        )[receptionId];
        var summary = outcome.Result.Match(
            left: error => throw new InvalidOperationException(error.ToString()),
            right: value => value.Result
        );
        return JsonDocument.Parse(JsonSerializer.Serialize(summary, AssessmentJson));
    }

    private static async Task<string> ReadSnapshotTextAsync(
        TestDatabase database,
        Guid receptionId,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ReceptionPathAssessments.Where(row => row.ReceptionId == receptionId)
            .Select(row => row.Result)
            .SingleAsync(token);
    }

    private static async Task<Guid> ReadPacketIdAsync(
        TestDatabase database,
        Guid receptionId,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .MeshPacketReceptions.Where(row => row.Id == receptionId)
            .Select(row => row.PacketId!.Value)
            .SingleAsync(token);
    }

    private static async Task<Guid> ReadContentIdAsync(
        TestDatabase database,
        Guid receptionId,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .MeshPacketReceptions.Where(row => row.Id == receptionId)
            .Select(row => row.Packet!.ContentId)
            .SingleAsync(token);
    }

    private static async Task<Guid[]> ReadObservationSourceReceptionsAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .NeighbourObservations.Select(row => row.SourceReceptionId)
            .ToArrayAsync(token);
    }

    public class DatabaseTemplate : IAsyncLifetime
    {
        private TestDatabase? template;

        public Task InitializeAsync() => Task.CompletedTask;

        internal async Task<TestDatabase> CreateAsync(CancellationToken cancellationToken)
        {
            // xUnit runs this class serially. Offline cases never need PostgreSQL.
            template ??= await TestDatabase.CreateAsync(null, cancellationToken);
            return await TestDatabase.CreateAsync(template, cancellationToken);
        }

        public async Task DisposeAsync()
        {
            if (template is not null)
            {
                await template.DisposeAsync();
            }
        }
    }

    internal class TestDatabase(string connectionString, string adminConnectionString, string name)
        : IDbContextFactory<TrackingDbContext>,
            IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;
        public KnowledgeReadInterceptor KnowledgeReads { get; } = new();
        public HopPrefixPolicy Policy { get; set; } = new();
        public ReportDeliveryOptions Options { get; set; } =
            new()
            {
                IngestionQueue = "path_in_" + Guid.NewGuid().ToString("N"),
                ContentQueue = "path_content_" + Guid.NewGuid().ToString("N"),
                QuarantineQueue = "path_failed_" + Guid.NewGuid().ToString("N"),
                RetryDelaySeconds = 0,
            };

        public TrackingDbContext CreateDbContext() => CreateDbContext([]);

        public TrackingDbContext CreateDbContext(params IInterceptor[] interceptors) =>
            new(
                TrackingDatabase
                    .Configure(new DbContextOptionsBuilder<TrackingDbContext>(), ConnectionString)
                    .AddInterceptors(KnowledgeReads)
                    .AddInterceptors(interceptors)
                    .Options
            );

        private string Name { get; } = name;

        public static async Task<TestDatabase> CreateAsync(
            TestDatabase? template,
            CancellationToken cancellationToken
        )
        {
            var admin = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1",
                Port = int.Parse(Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT")!),
                Username = "pgmq_test",
                Database = "postgres",
                Pooling = false,
                Timeout = 5,
                CommandTimeout = 15,
            };
            var name = template is null
                ? $"path_template_{Guid.NewGuid():N}"
                : $"path_test_{Guid.NewGuid():N}";
            var adminConnectionString = admin.ConnectionString;
            admin.Database = name;
            TestDatabase? database = null;
            try
            {
                await using (var connection = new NpgsqlConnection(adminConnectionString))
                {
                    await connection.OpenAsync(cancellationToken);
                    var sql = template is null
                        ? $"CREATE DATABASE {name}"
                        : $"CREATE DATABASE {name} TEMPLATE {template.Name}";
                    await using var create = new NpgsqlCommand(sql, connection);
                    // Finish the bounded DDL before observing cancellation so that cleanup
                    // knows whether this test owns a database.
                    cancellationToken.ThrowIfCancellationRequested();
                    await create.ExecuteNonQueryAsync(CancellationToken.None);
                    database = new TestDatabase(
                        admin.ConnectionString,
                        adminConnectionString,
                        name
                    );
                }
                cancellationToken.ThrowIfCancellationRequested();
                await using var db = database.CreateDbContext();
                if (template is null)
                {
                    await db.Database.MigrateAsync(cancellationToken);
                    return database;
                }

                // Queue names, messages and FIFO indexes belong only to the clone.
                await db.Database.OpenConnectionAsync(cancellationToken);
                var queue = new NpgmqClient((NpgsqlConnection)db.Database.GetDbConnection());
                await queue.CreateQueueAsync(database.Options.IngestionQueue, cancellationToken);
                await queue.CreateQueueAsync(database.Options.ContentQueue, cancellationToken);
                await queue.CreateFifoIndexAsync(database.Options.ContentQueue, cancellationToken);
                await queue.CreateQueueAsync(database.Options.QuarantineQueue, cancellationToken);
                return database;
            }
            catch (Exception setup) when (database is not null)
            {
                try
                {
                    await database.DisposeAsync();
                }
                catch (Exception cleanup)
                {
                    throw new AggregateException(setup, cleanup);
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var connection = new NpgsqlConnection(adminConnectionString);
            await connection.OpenAsync(timeout.Token);
            await using var drop = new NpgsqlCommand(
                $"DROP DATABASE {Name} WITH (FORCE)",
                connection
            );
            await drop.ExecuteNonQueryAsync(timeout.Token);
        }
    }

    internal class KnowledgeReadInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public int Count => Commands.Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            var sql = command.CommandText;
            var readsCatalogue =
                sql.Contains("FROM node_information", StringComparison.Ordinal)
                && sql.Contains("\"Role\"", StringComparison.Ordinal);
            // Staging a qualifying ADVERT still checks whether its own source already exists.
            var readsObservationRows =
                sql.Contains("FROM neighbour_observations", StringComparison.Ordinal)
                && !sql.StartsWith("SELECT EXISTS", StringComparison.Ordinal);
            if (
                sql.StartsWith("SELECT", StringComparison.Ordinal)
                && (readsCatalogue || readsObservationRows)
            )
            {
                Commands.Add(sql);
            }
            return ValueTask.FromResult(result);
        }
    }

    private class FailAssessmentSave(Exception cause) : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                eventData
                    .Context!.ChangeTracker.Entries<ReceptionPathAssessment>()
                    .Any(entry => entry.State == EntityState.Added)
            )
            {
                Attempts++;
                throw cause;
            }
            return ValueTask.FromResult(result);
        }
    }

    private class PathPgmqTheoryAttribute : TheoryAttribute
    {
        public PathPgmqTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT") is null)
            {
                Skip = "Requires the explicitly provisioned disposable PostgreSQL instance.";
            }
        }
    }
}
