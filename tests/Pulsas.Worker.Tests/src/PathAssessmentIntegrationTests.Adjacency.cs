using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.Worker.Tests;

// End-to-end benchmark for directed neighbour and bridge-graph reads over a real 24h
// synthetic chain, using the shared growth-fixture ingestion and assessment helpers.
// Advert support observations are seeded before the window, so neighbour and graph
// evidence comes from the in-window resolved chain (plus the target adverts' own
// first-hop edge). The bounded suite seeds a small slice; set
// PULSAS_PATH_ADJACENCY_RECEPTIONS to scale it (e.g. 32000 = 480000 hops).
public partial class PathAssessmentIntegrationTests
{
    private const string AdjacencyReceptionsHook = "PULSAS_PATH_ADJACENCY_RECEPTIONS";
    private const string AdjacencyOutputHook = "PULSAS_PATH_ADJACENCY_OUT";
    private const int AdjacencyBoundedReceptions = 12;
    private const int AdjacencyHopCount = 15;

    [PgmqFact]
    public async Task Path_evidence_adjacency_benchmark()
    {
        var receptions = Environment.GetEnvironmentVariable(AdjacencyReceptionsHook) is { } wanted
            ? int.Parse(wanted, CultureInfo.InvariantCulture)
            : AdjacencyBoundedReceptions;
        Assert.InRange(receptions, 1, 60_000);
        using var timeout = new CancellationTokenSource(
            receptions >= 1000 ? TimeSpan.FromHours(4) : TimeSpan.FromMinutes(5)
        );
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);

        using var advertiser = AdvertSigningKey.Generate();
        using var observer = AdvertSigningKey.Generate();
        var chain = new AdvertSigningKey[AdjacencyHopCount];
        var used = new HashSet<byte> { advertiser.PublicKey[0], observer.PublicKey[0] };
        try
        {
            for (var i = 0; i < chain.Length; i++)
            {
                chain[i] = MeasurementKey(used);
                used.Add(chain[i].PublicKey[0]);
            }
            var observerHex = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var at = now.AddHours(-25);
            var seedWatch = Stopwatch.StartNew();
            // Advert support observations stay before the query window: registration and
            // first-hop evidence must not create in-window neighbours or graph edges.
            var support = at.AddHours(-1);
            var sequence = 0;
            DateTimeOffset NextSupport() => support.AddSeconds(++sequence);

            await using (var db = database.CreateDbContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                foreach (
                    var (key, name) in chain
                        .Select((key, i) => (key, $"chain-{i}"))
                        .Prepend((advertiser, "advertiser"))
                )
                {
                    var stamp = NextSupport();
                    var id = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(key, stamp, $"register-{name}", []),
                        stamp,
                        token
                    );
                    await MeasurementAssessAsync(db, id, token);
                    db.ChangeTracker.Clear();
                }
                var prefix = chain.SelectMany(key => key.PublicKey.Take(1)).ToArray();
                var edge = NextSupport();
                var edgeId = await MeasurementIngestAsync(
                    database,
                    db,
                    observer,
                    observerHex,
                    MeasurementAdvert(advertiser, edge, "edge-advertiser", [.. prefix[..1]]),
                    edge,
                    token
                );
                await MeasurementAssessAsync(db, edgeId, token);
                db.ChangeTracker.Clear();
                for (var i = 0; i < chain.Length - 1; i++)
                {
                    var stamp = NextSupport();
                    var id = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(
                            chain[i],
                            stamp,
                            $"edge-{i}",
                            [.. prefix.Skip(i + 1).Take(1)]
                        ),
                        stamp,
                        token
                    );
                    await MeasurementAssessAsync(db, id, token);
                    db.ChangeTracker.Clear();
                }
                await transaction.CommitAsync(token);
            }
            var supportSeed = seedWatch.Elapsed.TotalSeconds;
            seedWatch.Restart();

            var path = chain.SelectMany(key => key.PublicKey.Take(1)).ToArray();
            var start = at.AddMinutes(10);
            var step = TimeSpan.FromTicks(TimeSpan.FromHours(23).Ticks / receptions);
            for (var begin = 0; begin < receptions; begin += 100)
            {
                await using var db = database.CreateDbContext();
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                for (var i = begin; i < Math.Min(begin + 100, receptions); i++)
                {
                    var stamp = start + TimeSpan.FromTicks(step.Ticks * i);
                    var id = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(advertiser, stamp, $"target-{i}", path),
                        stamp,
                        token
                    );
                    await MeasurementAssessAsync(db, id, token);
                    db.ChangeTracker.Clear();
                }
                await transaction.CommitAsync(token);
            }
            var targetSeed = seedWatch.Elapsed.TotalSeconds;

            var ids = new Guid[chain.Length];
            for (var i = 0; i < chain.Length; i++)
            {
                ids[i] = await ReadNodeIdAsync(database, chain[i], token);
            }
            var middleIndex = chain.Length / 2;
            var middle = ids[middleIndex];
            var observerId = await ReadNodeIdAsync(database, observer, token);
            var advertiserId = await ReadNodeIdAsync(database, advertiser, token);
            long hopCount;
            await using (var db = database.CreateDbContext())
            {
                hopCount = await db.ResolvedHops.CountAsync(token);
            }
            Assert.True(
                hopCount >= (long)receptions * AdjacencyHopCount,
                $"{receptions} receptions produced only {hopCount} resolved hops."
            );

            var reads = new PathEvidenceManager(database, database.Policy);
            var from = Instant.FromDateTimeOffset(at);
            var to = from + Duration.FromHours(24);
            var firstHour = HistoryRetention.Hour(Instant.FromDateTimeOffset(start));
            long windowReceptions;
            await using (var db = database.CreateDbContext())
            {
                windowReceptions = await db.MeshPacketReceptions.CountAsync(
                    r =>
                        r.Observer.PublicKey == observer.PublicKey.ToArray()
                        && r.ArrivedAt >= from
                        && r.ArrivedAt < to,
                    token
                );
            }
            Assert.Equal(receptions, windowReceptions);
            var lifecycle = NodeLifecycleConfiguration.Read(_ => null);
            var selection = new Neighbours(middle, from, to);
            var rawLinks = await reads.ReadNeighboursAsync(selection, token);
            var (rawGraph, _) = await reads.ReadGraphAsync(from, to, lifecycle, token);

            var compactor = new TrafficCompactionManager(database, new(), database.Policy);
            var nowInstant = Instant.FromDateTimeOffset(now);
            var watch = Stopwatch.StartNew();
            var hours = (await compactor.PendingAsync(new(nowInstant), token))
                .Where(h => h >= firstHour)
                .ToArray();
            foreach (var hour in hours)
            {
                Assert.Equal(
                    ITrafficCompactionManager.Outcome.Completed,
                    await compactor.CompactAsync(new(hour, nowInstant), token)
                );
            }
            var compaction = watch.Elapsed.TotalMilliseconds;
            long linkRows;
            long linkBytes;
            await using (var db = database.CreateDbContext())
            {
                linkRows = await db.LinkTrafficHours.LongCountAsync(token);
                linkBytes = await db
                    .Database.SqlQuery<long>(
                        $"SELECT pg_total_relation_size('link_traffic_hours') AS \"Value\""
                    )
                    .SingleAsync(token);
            }
            Assert.Equal(hours.Length * AdjacencyHopCount, linkRows);

            watch.Restart();
            await reads.ReadNeighboursAsync(selection, token);
            var neighboursCold = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var links = await reads.ReadNeighboursAsync(selection, token);
            var neighbours = watch.Elapsed.TotalMilliseconds;

            Assert.Equal<Link>(rawLinks, links);
            Assert.Equal(2, links.Length);
            var consecutive = links.Where(l => l.Evidence == Evidence.ConsecutiveHops).ToArray();
            Assert.Equal(2, consecutive.Length);
            Assert.Contains(consecutive, l =>
                l.FromId == ids[middleIndex - 1] && l.ToId == Option.Some(middle)
            );
            Assert.Contains(consecutive, l =>
                l.FromId == middle && l.ToId == Option.Some(ids[middleIndex + 1])
            );
            Assert.All(consecutive, l =>
            {
                Assert.Equal(receptions, l.ReceptionCount);
                Assert.Equal(hours.Length, l.ActiveHours);
                Assert.Equal(hours.Select(h => h.InUtc().Date).Distinct().Count(), l.ActiveDays);
                Assert.Equal(0, l.SnrCount);
                Assert.Equal(Option<double>.None, l.AverageSnr);
            });
            Assert.All(links, l => Assert.False(l.Reciprocal));

            watch.Restart();
            await reads.ReadGraphAsync(from, to, lifecycle, token);
            var graphCold = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var (graph, revision) = await reads.ReadGraphAsync(from, to, lifecycle, token);
            var graphRead = watch.Elapsed.TotalMilliseconds;
            Assert.True(rawGraph.Edges.SetEquals(graph.Edges));
            Assert.True(rawGraph.Repeaters.SetEquals(graph.Repeaters));
            watch.Restart();
            var impacts = graph.Measure(token);
            var measure = watch.Elapsed.TotalMilliseconds;

            var expected = new HashSet<(Guid From, Guid To)>();
            // The target adverts are the only in-window advert evidence; support adverts
            // stay before the window. Their resolved first hop adds exactly this one edge.
            expected.Add((advertiserId, ids[0]));
            for (var i = 0; i < ids.Length - 1; i++)
            {
                expected.Add((ids[i], ids[i + 1]));
            }
            Assert.Equal(expected.Count, graph.Edges.Count);
            Assert.All(expected, edge => Assert.Contains(edge, graph.Edges));
            Assert.DoesNotContain(graph.Edges, edge => edge.To == observerId);
            Assert.Equal(chain.Length + 1, graph.Repeaters.Count);
            Assert.Contains(middle, graph.Repeaters);
            Assert.DoesNotContain(observerId, graph.Repeaters);
            Assert.True(impacts.ContainsKey(middle));

            // The small fixture has empty hours between receptions. Use its first hour
            // alone. At benchmark scale every hour between the targets has evidence.
            var fullFrom = hours[0];
            var contiguous = hours[^1] - fullFrom == Duration.FromHours(hours.Length - 1);
            var fullTo = (contiguous ? hours[^1] : fullFrom) + Duration.FromHours(1);
            var noHops = new TrafficReadInterceptor(command =>
                Assert.DoesNotContain("resolved_hops", command.CommandText)
            );
            var covered = new PathEvidenceManager(
                new ChannelReadTestFactory(() => database.CreateDbContext(noHops)),
                database.Policy
            );
            watch.Restart();
            var fullLinks = await covered.ReadNeighboursAsync(new(middle, fullFrom, fullTo), token);
            var fullNeighbours = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var (fullGraph, _) = await covered.ReadGraphAsync(fullFrom, fullTo, lifecycle, token);
            var fullGraphRead = watch.Elapsed.TotalMilliseconds;
            Assert.Equal(2, fullLinks.Length);
            if (contiguous)
            {
                Assert.Equal<Link>(rawLinks, fullLinks);
            }
            Assert.True(rawGraph.Edges.SetEquals(fullGraph.Edges));
            Assert.True(rawGraph.Repeaters.SetEquals(fullGraph.Repeaters));

            await using var gateway = BuildLiveGateway(
                database,
                clock: new FixedAssessmentClock(to)
            );
            await StartLiveGatewayAsync(gateway, token);
            using var client = LiveHttpClient(gateway);
            const string neighboursQuery = """
                query ($id: ID!, $from: Instant!, $to: Instant!) {
                  meshNodeNeighbours(nodeId:$id, from:$from, to:$to) {
                    fromId toId listenerId evidence reciprocal receptionCount
                  }
                }
                """;
            var variables = new
            {
                id = middle,
                from = at.UtcDateTime,
                to = at.AddHours(24).UtcDateTime,
            };
            var warmup = await PostGraphqlQueryAsync(client, neighboursQuery, variables, token);
            Assert.False(warmup.TryGetProperty("errors", out _), warmup.ToString());
            watch.Restart();
            var neighboursResult = await PostGraphqlQueryAsync(
                client,
                neighboursQuery,
                variables,
                token
            );
            var graphqlNeighbours = watch.Elapsed.TotalMilliseconds;
            Assert.False(
                neighboursResult.TryGetProperty("errors", out var neighbourErrors),
                neighbourErrors.ToString()
            );
            Assert.Equal(
                2,
                neighboursResult
                    .GetProperty("data")
                    .GetProperty("meshNodeNeighbours")
                    .GetArrayLength()
            );

            const string bridgeQuery = """
                query ($nodeId: ID!) {
                  meshNodeBridge(nodeId:$nodeId, period: DAY) {
                    calculatedAt nodeCount edgeCount impact { score lostPairs detourPairs }
                  }
                }
                """;
            async Task<JsonElement> ReadBridgeAsync()
            {
                var result = await PostGraphqlQueryAsync(
                    client,
                    bridgeQuery,
                    new { nodeId = middle },
                    token
                );
                Assert.False(result.TryGetProperty("errors", out var errors), errors.ToString());
                return result.GetProperty("data").GetProperty("meshNodeBridge");
            }
            watch.Restart();
            var bridge = await ReadBridgeAsync();
            using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100)))
            {
                while (bridge.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(
                        watch.Elapsed < TimeSpan.FromMinutes(2),
                        "The bridge snapshot did not become ready."
                    );
                    Assert.True(await timer.WaitForNextTickAsync(token));
                    bridge = await ReadBridgeAsync();
                }
            }
            var bridgeCold = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            var warmBridge = await ReadBridgeAsync();
            var bridgeWarm = watch.Elapsed.TotalMilliseconds;
            Assert.NotEqual(JsonValueKind.Null, warmBridge.ValueKind);
            Assert.Equal(chain.Length + 1, warmBridge.GetProperty("nodeCount").GetInt32());
            Assert.Equal(expected.Count, warmBridge.GetProperty("edgeCount").GetInt32());
            Assert.NotEqual(JsonValueKind.Null, warmBridge.GetProperty("impact").ValueKind);

            Assert.True(neighbours < 2000, $"Neighbours took {neighbours:F0} ms.");
            Assert.True(graphRead < 2000, $"Bridge graph took {graphRead:F0} ms.");
            Assert.True(
                graphqlNeighbours < 3000,
                $"GraphQL neighbours took {graphqlNeighbours:F0} ms."
            );
            Assert.True(bridgeCold < 3000, $"Cold bridge took {bridgeCold:F0} ms.");
            Assert.True(bridgeWarm < 3000, $"Warm bridge took {bridgeWarm:F0} ms.");

            var line =
                $"ADJACENCY receptions={receptions} hops={hopCount} "
                + $"supportSeed={supportSeed:F1}s targetSeed={targetSeed:F1}s "
                + $"compaction={compaction:F0}ms hours={hours.Length} linkRows={linkRows} linkBytes={linkBytes} "
                + $"fullNeighbours={fullNeighbours:F0}ms fullGraph={fullGraphRead:F0}ms "
                + $"neighboursCold={neighboursCold:F0}ms neighbours={neighbours:F0}ms "
                + $"graphCold={graphCold:F0}ms graph={graphRead:F0}ms measure={measure:F0}ms "
                + $"graphqlNeighbours={graphqlNeighbours:F0}ms "
                + $"bridgeCold={bridgeCold:F0}ms bridgeWarm={bridgeWarm:F0}ms "
                + $"nodes={chain.Length + 1} edges={expected.Count} revision={revision}";
            await WriteAdjacencyAsync(line);
        }
        finally
        {
            foreach (var key in chain)
            {
                key?.Dispose();
            }
        }
    }

    private static async Task WriteAdjacencyAsync(string line)
    {
        if (Environment.GetEnvironmentVariable(AdjacencyOutputHook) is { } output)
        {
            await File.AppendAllTextAsync(output, line + Environment.NewLine);
        }
        else
        {
            Console.WriteLine(line);
        }
    }
}
