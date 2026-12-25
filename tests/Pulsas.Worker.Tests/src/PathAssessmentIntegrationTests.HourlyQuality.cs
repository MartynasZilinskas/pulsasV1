using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Analytics;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Hourly_quality_detail_matches_raw_evidence_and_skips_assessment_reads()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedObserverRegionsAsync(database, token, ["TST", "VNO"]);
        using var observer = AdvertSigningKey.Generate();
        using var second = AdvertSigningKey.Generate();
        using var firstCollision = GenerateWithPrefix(0x42);
        using var secondCollision = GenerateWithPrefix(0x42);
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(2);
        foreach (var key in new[] { firstCollision, secondCollision })
        {
            await ReceiveAndProcessAsync(
                database,
                observer,
                SignedAdvert(key, at.AddSeconds(1)),
                at.AddSeconds(1),
                token
            );
        }
        var ambiguous = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], [0x42], 1)
        );
        await ReceiveAndProcessAsync(database, observer, ambiguous, at.AddMinutes(1), token);
        await ReceiveAndProcessAsync(database, second, ambiguous, at.AddMinutes(2), token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [3], [], 1)
            ),
            at.AddMinutes(3),
            token
        );
        Guid observerId;
        await using (var regionDb = database.CreateDbContext())
        {
            observerId = await regionDb
                .Observers.Where(row => row.PublicKey == observer.PublicKey.ToArray())
                .Select(row => row.Id)
                .SingleAsync(token);
            var secondKey = second.PublicKey.ToArray();
            var secondId = await regionDb
                .Observers.Where(row => row.PublicKey == secondKey)
                .Select(row => row.Id)
                .SingleAsync(token);
            await regionDb
                .MeshPacketReceptions.Where(row => row.ObserverId == secondId)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.RegionCode, "VNO"),
                    token
                );
        }

        var window = new TrafficWindow(start, start + Duration.FromHours(1), [], [], []);
        var vnoWindow = window with { RegionCodes = ["VNO"] };
        var observerWindow = window with { ObserverIds = [observerId] };
        var retained = new PathEvidenceManager(database, database.Policy);
        var before = await retained.ReadQualityAsync(window, token);
        var vnoBefore = await retained.ReadQualityAsync(vnoWindow, token);
        var observerBefore = await retained.ReadQualityAsync(observerWindow, token);
        var width = Assert.Single(before.Widths);
        Assert.Equal(1, width.Width);
        Assert.Equal(2, width.Ambiguous);
        var collision = Assert.Single(before.Collisions);
        Assert.Equal(1, collision.Width);
        Assert.Equal("42", collision.Prefix);
        Assert.Equal(2, collision.Ambiguous);
        Assert.Equal(2, collision.CandidateIds.Length);
        Assert.Equal(collision.CandidateIds.ToArray(), collision.CatalogueIds.ToArray());
        Assert.Equal(2, before.Observers.Length);
        Assert.Equal(new[] { "TST", "VNO" }, before.Regions.ToArray());
        Assert.Equal(1, Assert.Single(vnoBefore.Widths).Ambiguous);
        Assert.Equal(1, Assert.Single(observerBefore.Widths).Ambiguous);
        Assert.Equal(before.Regions.ToArray(), vnoBefore.Regions.ToArray());
        Assert.Equal(before.Observers.ToArray(), vnoBefore.Observers.ToArray());
        Assert.Equal(before.Regions.ToArray(), observerBefore.Regions.ToArray());
        Assert.Equal(before.Observers.ToArray(), observerBefore.Observers.ToArray());

        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        var commands = new List<string>();
        var capture = new TrafficReadInterceptor(command => commands.Add(command.CommandText));
        var aggregated = new PathEvidenceManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(capture)),
            database.Policy
        );
        var after = await aggregated.ReadQualityAsync(window, token);
        AssertQualityEqual(before, after);
        var vnoAfter = await aggregated.ReadQualityAsync(vnoWindow, token);
        AssertQualityEqual(vnoBefore, vnoAfter);
        var observerAfter = await aggregated.ReadQualityAsync(observerWindow, token);
        AssertQualityEqual(observerBefore, observerAfter);
        Assert.Equal(before.Regions.ToArray(), vnoAfter.Regions.ToArray());
        Assert.Equal(before.Observers.ToArray(), vnoAfter.Observers.ToArray());
        Assert.Equal(before.Regions.ToArray(), observerAfter.Regions.ToArray());
        Assert.Equal(before.Observers.ToArray(), observerAfter.Observers.ToArray());
        // A fully covered read must not touch evidence or saved assessments at all.
        Assert.DoesNotContain(commands, sql =>
            sql.Contains("reception_path_assessments", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(commands, sql =>
            sql.Contains("packet_contents", StringComparison.Ordinal)
        );
        Assert.DoesNotContain(commands, sql =>
            sql.Contains("neighbour_observations", StringComparison.Ordinal)
        );

        await using var db = database.CreateDbContext();
        var stored = await db
            .ObserverTrafficHours.Where(row => row.Start == start)
            .Select(row => row.QualityDetail)
            .ToArrayAsync(token);
        Assert.Equal(2, stored.Length);
        Assert.All(stored, detail =>
        {
            Assert.NotNull(detail);
            using var document = JsonDocument.Parse(detail);
            Assert.Equal(1, document.RootElement.GetProperty("Version").GetInt32());
        });
    }

    [PgmqFact]
    public async Task Hourly_quality_keeps_policy_excluded_hops_after_minimum_drops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(2);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [9], [0x42, 0x43], 1)
            ),
            at.AddMinutes(1),
            token
        );
        // Lowering the minimum does not undo exclusions recorded at assessment time.
        database.Policy = new(1);
        var window = new TrafficWindow(start, start + Duration.FromHours(1), [], [], []);
        var retained = new PathEvidenceManager(database, new(1));
        var before = await retained.ReadQualityAsync(window, token);
        var width = Assert.Single(before.Widths);
        Assert.Equal(2, width.Excluded);
        Assert.Equal(0, width.Resolved + width.Ambiguous + width.Unresolved + width.Unknown);
        var compaction = new TrafficCompactionManager(database, new(), new(1));
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        var after = await retained.ReadQualityAsync(window, token);
        AssertQualityEqual(before, after);
        Assert.Equal(2, Assert.Single(after.Widths).Excluded);
    }

    [PgmqFact]
    public async Task Hourly_quality_mixes_aggregated_hours_with_retained_edges()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var node = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var next = start + Duration.FromHours(1);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(node, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        var first = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    [node.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(45),
            token
        );
        var second = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [2],
                    [node.PublicKey[0]],
                    1
                )
            ),
            at.AddHours(1).AddMinutes(10),
            token
        );
        var window = new TrafficWindow(
            start + Duration.FromMinutes(30),
            next + Duration.FromHours(1),
            [],
            [],
            []
        );
        var retained = new PathEvidenceManager(database, database.Policy);
        var before = await retained.ReadQualityAsync(window, token);
        Assert.Equal(2, Assert.Single(before.Widths).Resolved);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(next, now), token));
        var after = await retained.ReadQualityAsync(window, token);
        AssertQualityEqual(before, after);
        Assert.Equal(1, await CountQualityDetailsAsync(database, next, token));
        Assert.Equal(0, await CountQualityDetailsAsync(database, start, token));

        await using (var db = database.CreateDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await TrafficCoverage.InvalidateAsync(
                db.MeshPacketReceptions.Where(row => row.Id == second),
                token
            );
            await transaction.CommitAsync(token);
        }
        var invalidated = await retained.ReadQualityAsync(window, token);
        AssertQualityEqual(before, invalidated);
        await using var verify = database.CreateDbContext();
        Assert.False(await TrafficCoverage.Complete(verify).AnyAsync(h => h.Start == next, token));
        Assert.True(await verify.MeshPacketReceptions.AnyAsync(row => row.Id == first, token));
    }

    [PgmqFact]
    public async Task Hourly_quality_reads_sparse_windows_in_one_fallback_query()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var node = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(9);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(node, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        for (var hour = 1; hour <= 7; hour += 2)
        {
            await ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.Flood,
                        PacketType.RawCustom,
                        [(byte)hour],
                        [node.PublicKey[0]],
                        1
                    )
                ),
                at.AddHours(hour).AddMinutes(5),
                token
            );
            Assert.Equal(
                Outcome.Completed,
                await compaction.CompactAsync(new(start + Duration.FromHours(hour), now), token)
            );
        }
        var window = new TrafficWindow(start, start + Duration.FromHours(8), [], [], []);
        var retained = new PathEvidenceManager(database, database.Policy);
        var before = await retained.ReadQualityAsync(window, token);
        var commands = new List<string>();
        var capture = new TrafficReadInterceptor(command => commands.Add(command.CommandText));
        var aggregated = new PathEvidenceManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(capture)),
            database.Policy
        );
        var after = await aggregated.ReadQualityAsync(window, token);
        Assert.Equal(4, Assert.Single(before.Widths).Resolved);
        AssertQualityEqual(before, after);
        // Four disjoint gaps would otherwise run four evidence scans.
        Assert.Equal(
            1,
            commands.Count(sql =>
                sql.Contains("reception_path_assessments", StringComparison.Ordinal)
            )
        );
    }

    [PgmqFact]
    public async Task Hourly_quality_pruning_clears_every_observer_detail_and_skips_rebuild()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var second = AdvertSigningKey.Generate();
        using var collision = GenerateWithPrefix(0x42);
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(collision, at.AddSeconds(1)),
            at.AddSeconds(1),
            token
        );
        var ambiguous = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [4], [0x42], 1)
        );
        await ReceiveAndProcessAsync(database, observer, ambiguous, at.AddMinutes(1), token);
        await ReceiveAndProcessAsync(database, second, ambiguous, at.AddMinutes(2), token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        Assert.Equal(2, await CountQualityDetailsAsync(database, start, token));
        var pruned = await new PacketRetentionManager(database, new("00:10:00")).CleanAsync(
            new(now),
            token
        );
        Assert.Equal(3, pruned.ReceptionsRemoved);
        await using var db = database.CreateDbContext();
        Assert.True(await db.TrafficPruningHours.AnyAsync(row => row.Start == start, token));
        Assert.Equal(
            0,
            await db
                .ObserverTrafficHours.Where(row => row.Start == start && row.QualityDetail != null)
                .CountAsync(token)
        );
        Assert.Equal(2, await db.ObserverTrafficHours.CountAsync(token));
        Assert.DoesNotContain(start, await compaction.PendingAsync(new(now), token));
        Assert.DoesNotContain(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.False(await compaction.BackfillQualityAsync(new(start, now), token));
        Assert.Equal(0, await CountQualityDetailsAsync(database, start, token));

        // A later unpruned replacement still cascades its detail with the hour row.
        var next = start + Duration.FromHours(1);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [5],
                    [collision.PublicKey[0]],
                    1
                )
            ),
            at.AddHours(1).AddMinutes(5),
            token
        );
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(next, now), token));
        Assert.Equal(1, await CountQualityDetailsAsync(database, next, token));
        Assert.Equal(
            2,
            await new TrafficCompactionManager(
                database,
                new("00:10:00", "00:20:00"),
                database.Policy
            ).ExpireAsync(new(now), token)
        );
        Assert.False(await db.ObserverTrafficHours.AnyAsync(row => row.Start == next, token));
    }

    [PgmqFact]
    public async Task Hourly_quality_backfills_legacy_detail_without_replacing_published_data()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var directOnly = AdvertSigningKey.Generate();
        using var node = AdvertSigningKey.Generate();
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(node, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        var flood = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [6],
                    [node.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(10),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            directOnly,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Request, [7])),
            at.AddMinutes(15),
            token
        );
        var window = new TrafficWindow(start, start + Duration.FromHours(1), [], [], []);
        var retained = new PathEvidenceManager(database, database.Policy);
        var expected = await retained.ReadQualityAsync(window, token);
        Assert.Equal(1, Assert.Single(expected.Widths).Resolved);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        Assert.Equal(2, await CountQualityDetailsAsync(database, start, token));
        var originals = await DetailsAsync(database, start, token);
        var published = await PublishedAsync(database, start, token);
        Guid directOnlyId;
        await using (var db = database.CreateDbContext())
        {
            directOnlyId = await db
                .Observers.Where(row => row.PublicKey == directOnly.PublicKey.ToArray())
                .Select(row => row.Id)
                .SingleAsync(token);
        }

        await ClearDetailsAsync(database, start, token);
        Assert.DoesNotContain(start, await compaction.PendingAsync(new(now), token));
        Assert.Contains(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.True(await compaction.BackfillQualityAsync(new(start, now), token));
        Assert.DoesNotContain(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.Equal(originals, await DetailsAsync(database, start, token));
        Assert.Equal(published, await PublishedAsync(database, start, token));
        AssertQualityEqual(expected, await retained.ReadQualityAsync(window, token));
        await using (var db = database.CreateDbContext())
        {
            var empty = await db
                .ObserverTrafficHours.Where(row =>
                    row.Start == start && row.ObserverId == directOnlyId
                )
                .Select(row => row.QualityDetail)
                .SingleAsync(token);
            using var document = JsonDocument.Parse(empty!);
            Assert.Equal(1, document.RootElement.GetProperty("Version").GetInt32());
            Assert.Empty(document.RootElement.GetProperty("Regions").EnumerateArray());
        }

        // Repeating the backfill leaves the same stored detail and source markers.
        Assert.False(await compaction.BackfillQualityAsync(new(start, now), token));
        Assert.Equal(originals, await DetailsAsync(database, start, token));
        Assert.Equal(published, await PublishedAsync(database, start, token));

        await ClearDetailsAsync(database, start, token);
        var mismatched = new TrafficCompactionManager(database, new(), new(2));
        Assert.DoesNotContain(start, await mismatched.PendingQualityAsync(new(now), token));
        Assert.False(await mismatched.BackfillQualityAsync(new(start, now), token));
        var expired = new TrafficCompactionManager(database, new("03:59:59"), new(1));
        Assert.DoesNotContain(start, await expired.PendingQualityAsync(new(now), token));
        Assert.False(await expired.BackfillQualityAsync(new(start, now), token));

        await using (var db = database.CreateDbContext())
        {
            await db
                .MeshPacketReceptions.Where(row => row.Id == flood)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.TrafficCompacted, false),
                    token
                );
        }
        Assert.DoesNotContain(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.False(await compaction.BackfillQualityAsync(new(start, now), token));
        await using (var db = database.CreateDbContext())
        {
            await db
                .MeshPacketReceptions.Where(row => row.Id == flood)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.TrafficCompacted, true),
                    token
                );
        }
        Assert.Contains(start, await compaction.PendingQualityAsync(new(now), token));

        await using (var db = database.CreateDbContext())
        {
            db.TrafficPruningHours.Add(new() { Start = start });
            await db.SaveChangesAsync(token);
        }
        Assert.DoesNotContain(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.False(await compaction.BackfillQualityAsync(new(start, now), token));
        await using (var db = database.CreateDbContext())
        {
            await db.TrafficPruningHours.Where(row => row.Start == start).ExecuteDeleteAsync(token);
        }
        Assert.Contains(start, await compaction.PendingQualityAsync(new(now), token));
        Assert.True(await compaction.BackfillQualityAsync(new(start, now), token));

        // An unversioned payload is not valid detail, so its hour reads evidence.
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => row.Start == start)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.QualityDetail, "{}"),
                    token
                );
        }
        Assert.DoesNotContain(start, await compaction.PendingQualityAsync(new(now), token));
        var commands = new List<string>();
        var capture = new TrafficReadInterceptor(command => commands.Add(command.CommandText));
        var reads = new PathEvidenceManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(capture)),
            database.Policy
        );
        AssertQualityEqual(expected, await reads.ReadQualityAsync(window, token));
        Assert.Contains(commands, sql =>
            sql.Contains("reception_path_assessments", StringComparison.Ordinal)
        );
    }

    private static async Task<string?[]> DetailsAsync(
        TestDatabase database,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ObserverTrafficHours.Where(row => row.Start == start)
            .OrderBy(row => row.ObserverId)
            .Select(row => row.QualityDetail)
            .ToArrayAsync(token);
    }

    private static async Task ClearDetailsAsync(
        TestDatabase database,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await db
            .ObserverTrafficHours.Where(row => row.Start == start)
            .ExecuteUpdateAsync(
                update => update.SetProperty(row => row.QualityDetail, (string?)null),
                token
            );
    }

    private static async Task<(
        string Totals,
        Instant? CompletedAt,
        int MinimumHopPrefixBytes,
        int Relays,
        long RelayPositions,
        bool AllCompacted
    )> PublishedAsync(TestDatabase database, Instant start, CancellationToken token)
    {
        await using var db = database.CreateDbContext();
        var hour = await db.TrafficHours.SingleAsync(row => row.Start == start, token);
        var relays = await db
            .RelayTrafficHours.Where(row => row.Start == start)
            .ToArrayAsync(token);
        return (
            hour.Totals,
            hour.CompletedAt,
            hour.MinimumHopPrefixBytes,
            relays.Length,
            relays.Sum(row => row.HopPositions),
            !await db.MeshPacketReceptions.AnyAsync(
                row =>
                    row.ArrivedAt >= start
                    && row.ArrivedAt < start + Duration.FromHours(1)
                    && !row.TrafficCompacted,
                token
            )
        );
    }

    private static async Task<int> CountQualityDetailsAsync(
        TestDatabase database,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ObserverTrafficHours.Where(row => row.Start == start && row.QualityDetail != null)
            .CountAsync(token);
    }

    private static void AssertQualityEqual(Quality expected, Quality actual)
    {
        Assert.Equal(expected.MinimumHopPrefixBytes, actual.MinimumHopPrefixBytes);
        Assert.Equal(expected.Widths.ToArray(), actual.Widths.ToArray());
        Assert.Equal(expected.Regions.ToArray(), actual.Regions.ToArray());
        Assert.Equal(expected.Observers.ToArray(), actual.Observers.ToArray());
        Assert.Equal(expected.Collisions.Length, actual.Collisions.Length);
        for (var i = 0; i < expected.Collisions.Length; i++)
        {
            var left = expected.Collisions[i];
            var right = actual.Collisions[i];
            Assert.Equal(left.Width, right.Width);
            Assert.Equal(left.Prefix, right.Prefix);
            Assert.Equal(left.Ambiguous, right.Ambiguous);
            Assert.Equal(left.CandidateIds.ToArray(), right.CandidateIds.ToArray());
            Assert.Equal(left.CatalogueIds.ToArray(), right.CatalogueIds.ToArray());
        }
    }
}
