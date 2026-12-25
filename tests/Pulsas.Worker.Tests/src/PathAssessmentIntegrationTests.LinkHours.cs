using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Hourly_links_match_raw_evidence_and_skip_resolved_hops_for_covered_windows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var b = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var c = GenerateExcludingPrefix(advertiser.PublicKey[0], b.PublicKey[0]);
        using var listener = GenerateExcludingPrefix(
            advertiser.PublicKey[0],
            b.PublicKey[0],
            c.PublicKey[0]
        );
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        var second = 1;
        foreach (var signed in new[] { b, c })
        {
            await ReceiveAndProcessAsync(
                database,
                listener,
                SignedAdvert(signed, at.AddSeconds(second)),
                at.AddSeconds(second),
                token
            );
            second++;
        }
        // Direct adverts reach the receiver node directly. Three samples over two
        // hours make the window average differ from an average of hourly averages.
        await ReceiveAndProcessAsync(
            database,
            b,
            SignedAdvert(advertiser, at.AddMinutes(5)),
            at.AddMinutes(5),
            token,
            rssi: -70,
            snr: 10
        );
        await ReceiveAndProcessAsync(
            database,
            b,
            SignedAdvert(advertiser, at.AddMinutes(6)),
            at.AddMinutes(6),
            token,
            rssi: -80,
            snr: 6
        );
        await ReceiveAndProcessAsync(
            database,
            b,
            SignedAdvert(advertiser, at.AddHours(1).AddMinutes(5)),
            at.AddHours(1).AddMinutes(5),
            token,
            rssi: -90,
            snr: 2
        );
        // A first-hop advert plus two flood paths: one repeats a directed pair, and
        // the reverse pair appears in the same path.
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvertWithWideFirstHop(advertiser, at.AddMinutes(8), [b.PublicKey[0]]),
            at.AddMinutes(8),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    [advertiser.PublicKey[0], b.PublicKey[0], c.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(10),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [2],
                    [
                        advertiser.PublicKey[0],
                        b.PublicKey[0],
                        advertiser.PublicKey[0],
                        b.PublicKey[0],
                    ],
                    1
                )
            ),
            at.AddMinutes(11),
            token
        );
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var bId = await ReadNodeIdAsync(database, b, token);
        var cId = await ReadNodeIdAsync(database, c, token);
        var raw = new PathEvidenceManager(database, database.Policy);
        var from = start;
        var to = start + Duration.FromHours(2);
        var before = await raw.ReadNeighboursAsync(new(bId, from, to), token);
        var (rawGraph, _) = await raw.ReadGraphAsync(
            from,
            to,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        Assert.Equal(6, before.Length);
        var direct = before.Single(link =>
            link.Evidence == Evidence.DirectAdvert && link.FromId == advertiserId
        );
        Assert.Equal(3, direct.ReceptionCount);
        Assert.Equal(2, direct.ActiveHours);
        Assert.Equal(1, direct.ActiveDays);
        Assert.Equal(Option.Some(-80d), direct.AverageRssi);
        Assert.Equal(Option.Some(6d), direct.AverageSnr);
        Assert.Equal(3, direct.RssiCount);
        var repeated = before.Single(link =>
            link.Evidence == Evidence.ConsecutiveHops
            && link.FromId == advertiserId
            && link.ToId == Option.Some(bId)
        );
        Assert.Equal(2, repeated.ReceptionCount);
        Assert.True(repeated.Reciprocal);

        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        Assert.Equal(
            Outcome.Completed,
            await compaction.CompactAsync(new(start + Duration.FromHours(1), now), token)
        );
        var after = await raw.ReadNeighboursAsync(new(bId, from, to), token);
        Assert.Equal(before.ToArray(), after.ToArray());
        var (graph, _) = await raw.ReadGraphAsync(
            from,
            to,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        Assert.Equal(rawGraph.Edges.Order().ToArray(), graph.Edges.Order().ToArray());
        Assert.Equal(rawGraph.Repeaters.Order().ToArray(), graph.Repeaters.Order().ToArray());

        await using var db = database.CreateDbContext();
        var stored = await db.LinkTrafficHours.Where(row => row.Start == start).ToArrayAsync(token);
        var storedDirect = Assert.Single(stored, row =>
            row.Evidence == LinkEvidenceKind.DirectAdvert
            && row.FromNodeId == advertiserId
            && row.ListenerId != null
        );
        Assert.Null(storedDirect.ToNodeId);
        Assert.Null(storedDirect.FirstHopPrefix);
        Assert.Equal(2, storedDirect.Receptions);
        var storedFirstHop = Assert.Single(stored, row =>
            row.Evidence == LinkEvidenceKind.AdvertFirstHop && row.FromNodeId == advertiserId
        );
        Assert.Equal(new byte[] { b.PublicKey[0] }, storedFirstHop.FirstHopPrefix!.ToArray());
        Assert.Null(storedFirstHop.ToNodeId);
        Assert.Null(storedFirstHop.ListenerId);
        Assert.Contains(stored, row =>
            row.Evidence == LinkEvidenceKind.ConsecutiveHops
            && row.FromNodeId == advertiserId
            && row.ToNodeId == bId
        );

        // Moderation hides the same links from both readers before any rebuild.
        await using (var moderate = database.CreateDbContext())
        {
            moderate.IdentityPolicies.Add(
                new IdentityPolicy { PublicKey = advertiser.PublicKey.ToArray(), Excluded = true }
            );
            await moderate.SaveChangesAsync(token);
        }
        Assert.DoesNotContain(await raw.ReadNeighboursAsync(new(bId, from, to), token), link =>
            link.FromId == advertiserId || link.ToId == Option.Some(advertiserId)
        );
        Assert.DoesNotContain(
            (await raw.ReadGraphAsync(from, to, NodeLifecycleConfiguration.Read(_ => null), token))
                .Graph
                .Edges,
            edge => edge.From == advertiserId || edge.To == advertiserId
        );

        // Deleting the other endpoint removes its evidence and stored identifying links.
        var key = Convert.ToHexStringLower(c.PublicKey.AsSpan());
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.DoesNotContain(await raw.ReadNeighboursAsync(new(bId, from, to), token), link =>
            link.FromId == cId || link.ToId == Option.Some(cId)
        );
        Assert.DoesNotContain(
            (await raw.ReadGraphAsync(from, to, NodeLifecycleConfiguration.Read(_ => null), token))
                .Graph
                .Edges,
            edge => edge.From == cId || edge.To == cId
        );
        await using var remaining = database.CreateDbContext();
        Assert.False(
            await remaining.LinkTrafficHours.AnyAsync(
                row => row.FromNodeId == cId || row.ToNodeId == cId,
                token
            )
        );
    }

    [PgmqFact]
    public async Task Hourly_links_read_mixed_windows_and_fall_back_for_late_or_mismatched_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var relay = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var listener = GenerateExcludingPrefix(advertiser.PublicKey[0], relay.PublicKey[0]);
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(relay, at.AddSeconds(1)),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            relay,
            SignedAdvert(advertiser, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        Task<Guid> Send(byte value, DateTimeOffset stamp) =>
            ReceiveAndProcessAsync(
                database,
                listener,
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.Flood,
                        PacketType.RawCustom,
                        [value],
                        [advertiser.PublicKey[0], relay.PublicKey[0]],
                        1
                    )
                ),
                stamp,
                token
            );
        await Send(1, at.AddMinutes(10));
        await Send(2, at.AddHours(1).AddMinutes(10));
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var relayId = await ReadNodeIdAsync(database, relay, token);
        var manager = new PathEvidenceManager(database, database.Policy);
        var from = start;
        var to = start + Duration.FromHours(2);
        var expected = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        var mixed = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        Assert.Equal(expected.ToArray(), mixed.ToArray());

        // A retained hour with traffic but no resolved links still completes as an
        // empty summary, so both readers use the covered path without raw hops.
        using var unknown = GenerateExcludingPrefix(
            advertiser.PublicKey[0],
            relay.PublicKey[0],
            listener.PublicKey[0]
        );
        var lonely = start + Duration.FromHours(3);
        var listenerId = await ReadNodeIdAsync(database, listener, token);
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [9],
                    [unknown.PublicKey[0]],
                    1
                )
            ),
            at.AddHours(3).AddMinutes(5),
            token
        );
        var lonelyWindow = new Neighbours(listenerId, lonely, lonely + Duration.FromHours(1));
        var lonelyExpected = await manager.ReadNeighboursAsync(lonelyWindow, token);
        var (lonelyExpectedGraph, _) = await manager.ReadGraphAsync(
            lonelyWindow.From,
            lonelyWindow.To,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        Assert.Empty(lonelyExpected);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(lonely, now), token));
        var lonelySql = new List<string>();
        var lonelyReads = new PathEvidenceManager(
            new ChannelReadTestFactory(() =>
                database.CreateDbContext(
                    new TrafficReadInterceptor(command => lonelySql.Add(command.CommandText))
                )
            ),
            database.Policy
        );
        Assert.Equal(
            lonelyExpected.ToArray(),
            (await lonelyReads.ReadNeighboursAsync(lonelyWindow, token)).ToArray()
        );
        var (lonelyGraph, _) = await lonelyReads.ReadGraphAsync(
            lonelyWindow.From,
            lonelyWindow.To,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        Assert.True(lonelyExpectedGraph.Edges.SetEquals(lonelyGraph.Edges));
        Assert.True(lonelyExpectedGraph.Repeaters.SetEquals(lonelyGraph.Repeaters));
        Assert.DoesNotContain(lonelySql, sql =>
            sql.Contains("resolved_hops", StringComparison.Ordinal)
        );
        await using (var db = database.CreateDbContext())
        {
            Assert.False(await db.LinkTrafficHours.AnyAsync(row => row.Start == lonely, token));
            Assert.NotNull(
                await db
                    .TrafficHours.Where(h => h.Start == lonely)
                    .Select(h => h.LinksCompletedAt)
                    .SingleAsync(token)
            );
        }

        // A late reception makes the first hour incomplete until it is replaced.
        await Send(3, at.AddMinutes(50));
        var late = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        Assert.Equal(
            1,
            late.Single(link =>
                link.Evidence == Evidence.DirectAdvert && link.FromId == advertiserId
            ).ReceptionCount
        );
        Assert.Equal(
            3,
            late.Single(link =>
                link.Evidence == Evidence.ConsecutiveHops
                && link.FromId == advertiserId
                && link.ToId == Option.Some(relayId)
            ).ReceptionCount
        );
        var unaligned = new Neighbours(
            relayId,
            start + Duration.FromMinutes(10),
            start + Duration.FromHours(2) + Duration.FromMinutes(30)
        );
        var expectedUnaligned = await manager.ReadNeighboursAsync(unaligned, token);
        var (expectedUnalignedGraph, _) = await manager.ReadGraphAsync(
            unaligned.From,
            unaligned.To,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        var commands = new List<string>();
        var capture = new TrafficReadInterceptor(command => commands.Add(command.CommandText));
        var observed = new PathEvidenceManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(capture)),
            database.Policy
        );
        Assert.Equal(
            late.ToArray(),
            (await observed.ReadNeighboursAsync(new(relayId, from, to), token)).ToArray()
        );
        Assert.Contains(commands, sql => sql.Contains("resolved_hops", StringComparison.Ordinal));
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        Assert.Equal(
            Outcome.Completed,
            await compaction.CompactAsync(new(start + Duration.FromHours(1), now), token)
        );
        commands.Clear();
        var replaced = await observed.ReadNeighboursAsync(new(relayId, from, to), token);
        Assert.Equal(
            3,
            replaced
                .Single(link =>
                    link.Evidence == Evidence.ConsecutiveHops
                    && link.FromId == advertiserId
                    && link.ToId == Option.Some(relayId)
                )
                .ReceptionCount
        );
        Assert.DoesNotContain(commands, sql =>
            sql.Contains("resolved_hops", StringComparison.Ordinal)
        );
        // The unaligned window keeps its partial first and last hours raw while
        // the middle hour is summarized.
        Assert.Equal(
            expectedUnaligned.ToArray(),
            (await manager.ReadNeighboursAsync(unaligned, token)).ToArray()
        );
        var (unalignedGraph, _) = await manager.ReadGraphAsync(
            unaligned.From,
            unaligned.To,
            NodeLifecycleConfiguration.Read(_ => null),
            token
        );
        Assert.True(expectedUnalignedGraph.Edges.SetEquals(unalignedGraph.Edges));

        // A mismatched hour policy is never read from the summary.
        commands.Clear();
        await new PathEvidenceManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(capture)),
            new(2)
        ).ReadNeighboursAsync(new(relayId, from, to), token);
        Assert.Contains(commands, sql => sql.Contains("resolved_hops", StringComparison.Ordinal));

        // Pruning removes identifying links and a first prune never rebuilds them.
        var pruned = await new PacketRetentionManager(database, new("00:20:00")).CleanAsync(
            new(now),
            token
        );
        Assert.Equal(6, pruned.ReceptionsRemoved);
        await using (var db = database.CreateDbContext())
        {
            Assert.True(await db.TrafficPruningHours.AnyAsync(row => row.Start == start, token));
            Assert.False(await db.LinkTrafficHours.AnyAsync(row => row.Start == start, token));
        }
        Assert.DoesNotContain(start, await compaction.PendingLinksAsync(new(now), token));
        Assert.False(await compaction.BackfillLinksAsync(new(start, now), token));
        Assert.Empty(await manager.ReadNeighboursAsync(new(relayId, from, to), token));

        // An unpruned legacy hour outside the detail window is not backfilled.
        var legacyHour = start + Duration.FromHours(2);
        await Send(4, at.AddHours(2).AddMinutes(10));
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(legacyHour, now), token));
        await using (var db = database.CreateDbContext())
        {
            await db
                .LinkTrafficHours.Where(row => row.Start == legacyHour)
                .ExecuteDeleteAsync(token);
            await db
                .TrafficHours.Where(row => row.Start == legacyHour)
                .ExecuteUpdateAsync(
                    set => set.SetProperty(row => row.LinksCompletedAt, (Instant?)null),
                    token
                );
        }
        var shortDetail = new TrafficCompactionManager(database, new("00:20:00"), database.Policy);
        Assert.DoesNotContain(legacyHour, await shortDetail.PendingLinksAsync(new(now), token));
        Assert.False(await shortDetail.BackfillLinksAsync(new(legacyHour, now), token));
    }

    [PgmqFact]
    public async Task Hourly_links_backfill_legacy_hour_without_replacing_published_data()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = GenerateWithPrefix(0x11);
        using var relay = GenerateWithPrefix(0x22);
        using var listener = GenerateWithPrefix(0x33);
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(relay, at.AddSeconds(1)),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(advertiser, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    [advertiser.PublicKey[0], relay.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(10),
            token
        );
        var relayId = await ReadNodeIdAsync(database, relay, token);
        var manager = new PathEvidenceManager(database, database.Policy);
        var lifecycle = NodeLifecycleConfiguration.Read(_ => null);
        var from = start;
        var to = start + Duration.FromHours(1);
        var links = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        var (graph, _) = await manager.ReadGraphAsync(from, to, lifecycle, token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));

        string published;
        (Guid NodeId, long HopPositions, long Receptions)[] relays;
        await using (var db = database.CreateDbContext())
        {
            published = await db
                .TrafficHours.Where(h => h.Start == start)
                .Select(h => h.Totals)
                .SingleAsync(token);
            relays = (
                await db
                    .RelayTrafficHours.Where(r => r.Start == start)
                    .OrderBy(r => r.NodeId)
                    .Select(r => new
                    {
                        r.NodeId,
                        r.HopPositions,
                        r.Receptions,
                    })
                    .ToArrayAsync(token)
            ).Select(r => (r.NodeId, r.HopPositions, r.Receptions)).ToArray();
        }

        async Task AssertReadersAsync()
        {
            Assert.Equal(
                links.ToArray(),
                (await manager.ReadNeighboursAsync(new(relayId, from, to), token)).ToArray()
            );
            var (current, _) = await manager.ReadGraphAsync(from, to, lifecycle, token);
            Assert.True(graph.Edges.SetEquals(current.Edges));
            Assert.True(graph.Repeaters.SetEquals(current.Repeaters));
        }

        // Drop the link detail as a legacy hour would be: the totals stay published.
        await ClearLinksAsync(database, start, token);
        Assert.Contains(start, await compaction.PendingLinksAsync(new(now), token));
        await AssertReadersAsync();
        Assert.True(await compaction.BackfillLinksAsync(new(start, now), token));
        Assert.DoesNotContain(start, await compaction.PendingLinksAsync(new(now), token));
        await AssertReadersAsync();
        await using (var db = database.CreateDbContext())
        {
            Assert.True(await db.LinkTrafficHours.AnyAsync(row => row.Start == start, token));
            Assert.NotNull(
                await db
                    .TrafficHours.Where(h => h.Start == start)
                    .Select(h => h.LinksCompletedAt)
                    .SingleAsync(token)
            );
            Assert.Equal(
                published,
                await db
                    .TrafficHours.Where(h => h.Start == start)
                    .Select(h => h.Totals)
                    .SingleAsync(token)
            );
            Assert.Equal(relays, (
                    await db
                        .RelayTrafficHours.Where(r => r.Start == start)
                        .OrderBy(r => r.NodeId)
                        .Select(r => new
                        {
                            r.NodeId,
                            r.HopPositions,
                            r.Receptions,
                        })
                        .ToArrayAsync(token)
                ).Select(r => (r.NodeId, r.HopPositions, r.Receptions)).ToArray());
        }

        // Repeating the backfill is a no-op for the same stored detail.
        Assert.False(await compaction.BackfillLinksAsync(new(start, now), token));
        await AssertReadersAsync();

        // A first prune racing the backfill wins: the flag update conflicts and
        // the whole backfill rolls back instead of resurrecting the detail.
        await ClearLinksAsync(database, start, token);
        var pruned = 0;
        var prune = new DuringHourSave(async ct =>
        {
            if (Interlocked.Increment(ref pruned) == 1)
            {
                await new PacketRetentionManager(database, new("00:20:00")).CleanAsync(
                    new(now),
                    ct
                );
            }
        });
        var racing = new TrafficCompactionManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(prune)),
            new(),
            database.Policy
        );
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            racing.BackfillLinksAsync(new(start, now), token)
        );
        Assert.Equal(
            PostgresErrorCodes.SerializationFailure,
            Assert.IsType<PostgresException>(error.GetBaseException()).SqlState
        );
        await using (var db = database.CreateDbContext())
        {
            Assert.True(await db.TrafficPruningHours.AnyAsync(row => row.Start == start, token));
            Assert.False(await db.LinkTrafficHours.AnyAsync(row => row.Start == start, token));
            Assert.Null(
                await db
                    .TrafficHours.Where(h => h.Start == start)
                    .Select(h => h.LinksCompletedAt)
                    .SingleAsync(token)
            );
            Assert.Equal(
                published,
                await db
                    .TrafficHours.Where(h => h.Start == start)
                    .Select(h => h.Totals)
                    .SingleAsync(token)
            );
        }
        Assert.False(await compaction.BackfillLinksAsync(new(start, now), token));
    }

    private static async Task ClearLinksAsync(
        TestDatabase database,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await db.LinkTrafficHours.Where(row => row.Start == start).ExecuteDeleteAsync(token);
        await db
            .TrafficHours.Where(h => h.Start == start)
            .ExecuteUpdateAsync(
                set => set.SetProperty(h => h.LinksCompletedAt, (Instant?)null),
                token
            );
    }

    [PgmqFact]
    public async Task Hourly_links_skip_gaps_and_ambiguous_first_hops_after_compaction()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = GenerateWithPrefix(0x11);
        using var relay = GenerateWithPrefix(0x22);
        using var listener = GenerateWithPrefix(0x33);
        using var unknown = GenerateWithPrefix(0x44);
        using var first = GenerateWithPrefix(0x42);
        using var second = GenerateWithPrefix(0x42);
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        var secondTick = 1;
        foreach (var key in new[] { relay, advertiser, first, second })
        {
            await ReceiveAndProcessAsync(
                database,
                listener,
                SignedAdvert(key, at.AddSeconds(secondTick)),
                at.AddSeconds(secondTick),
                token
            );
            secondTick++;
        }
        // A flood path whose middle key is unknown cannot join its neighbours.
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    [advertiser.PublicKey[0], unknown.PublicKey[0], relay.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(5),
            token
        );
        // A wide first hop that matches two catalogue nodes stays unresolved.
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvertWithWideFirstHop(advertiser, at.AddMinutes(6), [0x42]),
            at.AddMinutes(6),
            token
        );
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var relayId = await ReadNodeIdAsync(database, relay, token);
        var firstId = await ReadNodeIdAsync(database, first, token);
        var secondId = await ReadNodeIdAsync(database, second, token);
        var manager = new PathEvidenceManager(database, database.Policy);
        var from = start;
        var to = start + Duration.FromHours(1);
        var lifecycle = NodeLifecycleConfiguration.Read(_ => null);
        var expected = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        var expectedAmbiguous = await manager.ReadNeighboursAsync(
            new(advertiserId, from, to),
            token
        );
        var (expectedGraph, _) = await manager.ReadGraphAsync(from, to, lifecycle, token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        var actual = await manager.ReadNeighboursAsync(new(relayId, from, to), token);
        Assert.Equal(expected.ToArray(), actual.ToArray());
        Assert.DoesNotContain(actual, link =>
            link.Evidence == Evidence.ConsecutiveHops
            && link.FromId == advertiserId
            && link.ToId == Option.Some(relayId)
        );
        // The ambiguous prefix belongs to the two colliding nodes, not the relay: a
        // resolution bug would wrongly link the advertiser to one of them.
        var ambiguous = await manager.ReadNeighboursAsync(new(advertiserId, from, to), token);
        Assert.Equal(expectedAmbiguous.ToArray(), ambiguous.ToArray());
        Assert.DoesNotContain(ambiguous, link =>
            link.Evidence == Evidence.AdvertFirstHop
            && (link.ToId == Option.Some(firstId) || link.ToId == Option.Some(secondId))
        );
        var (graph, _) = await manager.ReadGraphAsync(from, to, lifecycle, token);
        Assert.True(expectedGraph.Edges.SetEquals(graph.Edges));
        Assert.DoesNotContain((advertiserId, relayId), graph.Edges);
        Assert.DoesNotContain((advertiserId, firstId), graph.Edges);
        Assert.DoesNotContain((advertiserId, secondId), graph.Edges);
        await using var db = database.CreateDbContext();
        var stored = await db.LinkTrafficHours.ToArrayAsync(token);
        Assert.Contains(stored, row =>
            row.FromNodeId == advertiserId
            && row.Evidence == LinkEvidenceKind.AdvertFirstHop
            && row.FirstHopPrefix![0] == 0x42
        );
        Assert.DoesNotContain(stored, row =>
            row.Evidence == LinkEvidenceKind.ConsecutiveHops
            && row.FromNodeId == advertiserId
            && row.ToNodeId == relayId
        );
    }

    [PgmqFact]
    public async Task Hourly_links_count_active_hours_and_days_once_and_expire_old_links()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var temporary = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var relay = GenerateExcludingPrefix(advertiser.PublicKey[0], temporary.PublicKey[0]);
        using var listener = GenerateExcludingPrefix(
            advertiser.PublicKey[0],
            temporary.PublicKey[0],
            relay.PublicKey[0]
        );
        var start = Instant.FromUtc(2026, 11, 9, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromDays(4);
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(relay, at.AddSeconds(1)),
            at.AddSeconds(1),
            token
        );
        var evidenceHours = new[] { 0, 0, 1, 24 };
        for (var i = 0; i < evidenceHours.Length; i++)
        {
            var stamp = at.AddHours(evidenceHours[i]).AddMinutes(10 + i);
            await ReceiveAndProcessAsync(
                database,
                relay,
                SignedAdvert(advertiser, stamp),
                stamp,
                token
            );
        }
        await ReceiveAndProcessAsync(
            database,
            relay,
            SignedAdvert(temporary, at.AddHours(24).AddMinutes(20)),
            at.AddHours(24).AddMinutes(20),
            token
        );
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var relayId = await ReadNodeIdAsync(database, relay, token);
        var temporaryId = await ReadNodeIdAsync(database, temporary, token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        foreach (var hour in new[] { 0, 1, 24 })
        {
            Assert.Equal(
                Outcome.Completed,
                await compaction.CompactAsync(new(start + Duration.FromHours(hour), now), token)
            );
        }
        var reads = new PathEvidenceManager(database, database.Policy);
        var day = await reads.ReadNeighboursAsync(
            new(relayId, start, start + Duration.FromHours(26)),
            token
        );
        var direct = Assert.Single(day, link =>
            link.Evidence == Evidence.DirectAdvert
            && link.FromId == advertiserId
            && link.ToId == Option.Some(relayId)
        );
        var listenerId = await ReadNodeIdAsync(database, listener, token);
        Assert.Equal(4, direct.ReceptionCount);
        Assert.Equal(3, direct.ActiveHours);
        Assert.Equal(2, direct.ActiveDays);
        // Refresh both older endpoints so the rolling window, not lifecycle expiry,
        // is what hides the temporary link from the shorter window.
        var fresh = now - Duration.FromHours(1);
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(temporary, fresh.ToDateTimeOffset()),
            fresh.ToDateTimeOffset(),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvert(relay, (fresh + Duration.FromMinutes(1)).ToDateTimeOffset()),
            (fresh + Duration.FromMinutes(1)).ToDateTimeOffset(),
            token
        );
        var recent = await reads.ReadNeighboursAsync(
            new(relayId, now - Duration.FromHours(24), now),
            token
        );
        Assert.Contains(recent, link =>
            link.FromId == relayId && link.ToId == Option.Some(listenerId)
        );
        Assert.DoesNotContain(recent, link =>
            link.FromId == temporaryId || link.ToId == Option.Some(temporaryId)
        );
        Assert.DoesNotContain(recent, link =>
            link.FromId == advertiserId || link.ToId == Option.Some(advertiserId)
        );
        var recentTemporary = await reads.ReadNeighboursAsync(
            new(temporaryId, now - Duration.FromHours(24), now),
            token
        );
        Assert.Contains(recentTemporary, link =>
            link.FromId == temporaryId && link.ToId == Option.Some(listenerId)
        );
        Assert.DoesNotContain(recentTemporary, link => link.ToId == Option.Some(relayId));
        foreach (var window in new[] { Duration.FromDays(7), Duration.FromDays(30) })
        {
            var old = Assert.Single(
                await reads.ReadNeighboursAsync(new(temporaryId, now - window, now), token),
                link => link.ToId == Option.Some(relayId)
            );
            Assert.Equal(1, old.ActiveHours);
            Assert.Equal(1, old.ActiveDays);
        }

        // Both endpoints stay active, but the graph drops the link outside the 24-hour
        // window and restores it once the window reaches its evidence.
        var lifecycle = NodeLifecycleConfiguration.Read(_ => null);
        var (recentGraph, _) = await reads.ReadGraphAsync(
            now - Duration.FromHours(24),
            now,
            lifecycle,
            token
        );
        Assert.Contains((temporaryId, listenerId), recentGraph.Edges);
        Assert.Contains((relayId, listenerId), recentGraph.Edges);
        Assert.DoesNotContain((temporaryId, relayId), recentGraph.Edges);
        var (weekGraph, _) = await reads.ReadGraphAsync(
            now - Duration.FromDays(7),
            now,
            lifecycle,
            token
        );
        Assert.Contains((temporaryId, relayId), weekGraph.Edges);

        // The endpoints stay present and recently active, but pruning removes the
        // identifying link from both readers.
        await new PacketRetentionManager(database, new("00:20:00")).CleanAsync(new(now), token);
        foreach (var window in new[] { Duration.FromDays(7), Duration.FromDays(30) })
        {
            Assert.DoesNotContain(
                await reads.ReadNeighboursAsync(new(relayId, now - window, now), token),
                link => link.FromId == temporaryId || link.ToId == Option.Some(temporaryId)
            );
            Assert.DoesNotContain(
                await reads.ReadNeighboursAsync(new(temporaryId, now - window, now), token),
                link => link.ToId == Option.Some(relayId)
            );
        }
        var (prunedGraph, _) = await reads.ReadGraphAsync(
            now - Duration.FromDays(7),
            now,
            lifecycle,
            token
        );
        Assert.DoesNotContain((temporaryId, relayId), prunedGraph.Edges);
        await using var db = database.CreateDbContext();
        Assert.False(await db.LinkTrafficHours.AnyAsync(token));
        Assert.True(await db.TrafficHours.AnyAsync(token));
        Assert.True(await db.MeshNodes.AnyAsync(row => row.Id == relayId, token));
        Assert.True(await db.MeshNodes.AnyAsync(row => row.Id == temporaryId, token));
    }

    [PgmqFact]
    public async Task Hourly_links_rebuild_after_excluding_observer_and_deleting_listener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = GenerateWithPrefix(0x11);
        using var relay = GenerateWithPrefix(0x22);
        using var observer = GenerateWithPrefix(0x33);
        var start =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant()) - Duration.FromHours(2);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(2);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(relay, at.AddSeconds(1)),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithWideFirstHop(advertiser, at.AddSeconds(2), [relay.PublicKey[0]]),
            at.AddSeconds(2),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    [advertiser.PublicKey[0], relay.PublicKey[0]],
                    1
                )
            ),
            at.AddMinutes(5),
            token
        );
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var relayId = await ReadNodeIdAsync(database, relay, token);
        var observerId = await ReadNodeIdAsync(database, observer, token);
        var manager = new PathEvidenceManager(database, database.Policy);
        var lifecycle = NodeLifecycleConfiguration.Read(_ => null);
        var from = start;
        var to = start + Duration.FromHours(1);
        Assert.Equal(
            Outcome.Completed,
            await new TrafficCompactionManager(database, new(), database.Policy).CompactAsync(
                new(start, now),
                token
            )
        );

        async Task<Link[]> LinksAsync() =>
            (await manager.ReadNeighboursAsync(new(relayId, from, to), token)).ToArray();

        async Task<(Guid From, Guid To)[]> EdgesAsync() =>
            (await manager.ReadGraphAsync(from, to, lifecycle, token)).Graph.Edges.ToArray();

        Assert.Contains(await LinksAsync(), link =>
            link.Evidence == Evidence.ConsecutiveHops
            && link.FromId == advertiserId
            && link.ToId == Option.Some(relayId)
        );
        Assert.Contains(await LinksAsync(), link =>
            link.Evidence == Evidence.DirectAdvert
            && link.FromId == relayId
            && link.ToId == Option.Some(observerId)
        );
        Assert.Contains((advertiserId, relayId), await EdgesAsync());
        Assert.Contains((relayId, observerId), await EdgesAsync());

        // Excluding the sole observer withdraws the third-party edge it supplied.
        var key = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token);
        Assert.DoesNotContain(await LinksAsync(), link =>
            link.FromId == advertiserId
            || link.FromId == observerId
            || link.ToId == Option.Some(observerId)
        );
        Assert.DoesNotContain((advertiserId, relayId), await EdgesAsync());
        Assert.DoesNotContain((relayId, observerId), await EdgesAsync());

        // Including it restores the rebuilt hour from the retained evidence.
        await AdminAsync(database, 0, ["include", key, "--confirm", key], token);
        Assert.Contains(await LinksAsync(), link =>
            link.Evidence == Evidence.ConsecutiveHops
            && link.FromId == advertiserId
            && link.ToId == Option.Some(relayId)
        );
        Assert.Contains(await LinksAsync(), link =>
            link.Evidence == Evidence.DirectAdvert
            && link.FromId == relayId
            && link.ToId == Option.Some(observerId)
        );
        Assert.Contains((advertiserId, relayId), await EdgesAsync());
        Assert.Contains((relayId, observerId), await EdgesAsync());

        // The stored listener is the observer row, not its node.
        Guid observerStoredId;
        await using (var db = database.CreateDbContext())
        {
            observerStoredId = await db
                .Observers.Where(row => row.PublicKey == observer.PublicKey.ToArray())
                .Select(row => row.Id)
                .SingleAsync(token);
            var rows = await db
                .LinkTrafficHours.Where(row => row.Start == start)
                .ToArrayAsync(token);
            Assert.Contains(rows, row => row.ListenerId == observerStoredId);
            Assert.Contains(rows, row => row.FromNodeId == advertiserId && row.ToNodeId == relayId);
        }

        // Deleting the listener removes its direct adverts and the third-party edge
        // that no remaining observer heard.
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.DoesNotContain(await LinksAsync(), link =>
            link.FromId == observerId
            || link.ToId == Option.Some(observerId)
            || link.FromId == advertiserId
        );
        Assert.DoesNotContain((advertiserId, relayId), await EdgesAsync());
        Assert.DoesNotContain((relayId, observerId), await EdgesAsync());
        await using (var stored = database.CreateDbContext())
        {
            var rows = await stored
                .LinkTrafficHours.Where(row => row.Start == start)
                .ToArrayAsync(token);
            Assert.DoesNotContain(rows, row => row.ListenerId == observerStoredId);
            // The deleted observer was the only source, so the whole hour is empty.
            Assert.Empty(rows);
        }
    }

    [PgmqFact]
    public async Task Identity_deletion_of_a_pure_advertiser_keeps_unrelated_first_hop_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var other = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var c = GenerateExcludingPrefix(advertiser.PublicKey[0], other.PublicKey[0]);
        using var watcher = GenerateExcludingPrefix(
            advertiser.PublicKey[0],
            other.PublicKey[0],
            c.PublicKey[0]
        );
        var start = Instant.FromUtc(2026, 11, 12, 10, 0);
        var at = start.ToDateTimeOffset();
        var now = start + Duration.FromHours(4);
        // The deleted identity is a pure advertiser: it never observes, so the deletion
        // has no listener id and must not match rows that merely have no listener.
        await ReceiveAndProcessAsync(
            database,
            watcher,
            SignedAdvert(advertiser, at.AddMinutes(5)),
            at.AddMinutes(5),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            watcher,
            SignedAdvert(c, at.AddMinutes(6)),
            at.AddMinutes(6),
            token
        );
        // An unrelated first-hop row keeps a null listener and null stored receiver,
        // sharing the null columns a pure advertiser leaves behind; it must survive.
        await ReceiveAndProcessAsync(
            database,
            watcher,
            SignedAdvertWithWideFirstHop(other, at.AddHours(1).AddMinutes(5), [c.PublicKey[0]]),
            at.AddHours(1).AddMinutes(5),
            token
        );
        var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
        var otherId = await ReadNodeIdAsync(database, other, token);
        var cId = await ReadNodeIdAsync(database, c, token);
        var watcherId = await ReadNodeIdAsync(database, watcher, token);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await compaction.CompactAsync(new(start, now), token));
        Assert.Equal(
            Outcome.Completed,
            await compaction.CompactAsync(new(start + Duration.FromHours(1), now), token)
        );
        var reads = new PathEvidenceManager(database, database.Policy);
        var unrelated = start + Duration.FromHours(1);
        Assert.Contains(await reads.ReadNeighboursAsync(new(cId, unrelated, now), token), link =>
            link.FromId == otherId && link.ToId == Option.Some(cId)
        );

        var key = Convert.ToHexStringLower(advertiser.PublicKey.AsSpan());
        var preview = await AdminAsync(database, 0, ["delete", key], token);
        // Only the advertiser's own row is identifying; the unrelated first-hop row
        // shares the null listener and stored receiver columns.
        Assert.Contains("IdentifiedHours = 1", preview);
        await AdminAsync(
            database,
            0,
            ["delete", key, "--confirm", preview.Split("Preview = ")[1][..64]],
            token
        );

        await using var db = database.CreateDbContext();
        Assert.True(await db.TrafficHours.AnyAsync(h => h.Start == unrelated, token));
        Assert.Contains(
            await db.LinkTrafficHours.Where(h => h.Start == unrelated).ToArrayAsync(token),
            row => row.FromNodeId == otherId && row.ToNodeId == null && row.ListenerId == null
        );
        Assert.False(
            await db.LinkTrafficHours.AnyAsync(
                row => row.FromNodeId == advertiserId || row.ToNodeId == advertiserId,
                token
            )
        );
        Assert.Contains(await reads.ReadNeighboursAsync(new(cId, unrelated, now), token), link =>
            link.FromId == otherId
            && link.ToId == Option.Some(cId)
            && link.Evidence == Evidence.AdvertFirstHop
        );
        Assert.DoesNotContain(
            await reads.ReadNeighboursAsync(new(watcherId, start, now), token),
            link => link.FromId == advertiserId || link.ToId == Option.Some(advertiserId)
        );
    }
}
