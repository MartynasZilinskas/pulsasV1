using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.TrafficGenerator;
using Pulsas.TrafficGenerator.Simulation;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Bridge_stale_relay_requires_recent_resolved_credit_without_refreshing_its_advert()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var a = AdvertSigningKey.Generate();
        using var b = GenerateExcludingPrefix(a.PublicKey[0]);
        using var c = AdvertSigningKey.Generate();
        using var listener = AdvertSigningKey.Generate();
        var now =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant()) - Duration.FromHours(1);
        var at = now.ToDateTimeOffset();
        var old = at.AddDays(-4);
        await ReceiveAndProcessAsync(database, c, SignedAdvert(b, old), at, token);
        var prefix = b.PublicKey.AsSpan(0, 2).ToArray();
        Assert.True(PacketCodec.TryDecode(SignedAdvert(a, at), out var advert));
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.Advert,
                    advert.Payload.AsSpan(),
                    prefix,
                    2
                )
            ),
            at,
            token
        );
        var aId = await ReadNodeIdAsync(database, a, token);
        var bId = await ReadNodeIdAsync(database, b, token);
        async Task<DirectedGraph> Read(int width, int minutes) =>
            (
                await new PathEvidenceManager(database, new(width)).ReadGraphAsync(
                    now,
                    now + Duration.FromMinutes(minutes),
                    NodeLifecycleConfiguration.Read(_ => null),
                    token
                )
            ).Graph;
        var before = await Read(2, 1);
        Assert.DoesNotContain(bId, before.Repeaters);
        await ReceiveAndProcessAsync(
            database,
            c,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], prefix, 2)
            ),
            at.AddMinutes(1),
            token
        );
        var current = await Read(2, 2);
        Assert.Contains((aId, bId), current.Edges);
        Assert.Equal(1, current.Measure(token)[bId].LostPairs);
        Assert.DoesNotContain(bId, (await Read(3, 2)).Repeaters);
        // A single resolved hop has no adjacent pair but still qualifies this stale relay.
        var traffic = new TrafficCompactionManager(database, new(), new(2));
        Assert.Equal(
            ITrafficCompactionManager.Outcome.Completed,
            await traffic.CompactAsync(new(now, now + Duration.FromHours(1)), token)
        );
        var covered = await Read(2, 60);
        Assert.True(current.Edges.SetEquals(covered.Edges));
        Assert.Contains(bId, covered.Repeaters);
        Assert.DoesNotContain(bId, (await Read(3, 60)).Repeaters);
        await using var db = database.CreateDbContext();
        Assert.Equal(
            old.ToUnixTimeSeconds(),
            await db
                .MeshNodes.Where(n => n.Id == bId)
                .Select(n => n.AdvertMetadataTimestamp)
                .SingleAsync(token)
        );
        db.MeshNodes.Add(NearKeyNode(b.PublicKey, 2, "colliding relay"));
        await db.SaveChangesAsync(token);
        var ambiguous = await Read(2, 2);
        Assert.DoesNotContain((aId, bId), ambiguous.Edges);
        Assert.Equal(0, ambiguous.Measure(token)[bId].Score);
        var afterCollision = await Read(2, 60);
        Assert.True(ambiguous.Edges.SetEquals(afterCollision.Edges));
        Assert.Contains(bId, afterCollision.Repeaters);
    }

    [PgmqFact]
    public async Task Bridge_background_snapshot_distinguishes_zero_from_missing_and_invalidates_after_exclusion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var a = AdvertSigningKey.Generate();
        using var b = AdvertSigningKey.Generate();
        using var c = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        await ReceiveAndProcessAsync(database, b, SignedAdvert(a, at), at, token);
        await ReceiveAndProcessAsync(database, c, SignedAdvert(b, at), at, token);
        var aId = await ReadNodeIdAsync(database, a, token);
        var bId = await ReadNodeIdAsync(database, b, token);
        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        async Task<JsonElement> Read(Guid nodeId)
        {
            var result = await PostGraphqlQueryAsync(
                client,
                "query($nodeId: ID!) { meshNodeBridge(nodeId:$nodeId, period: DAY) { calculatedAt nodeCount edgeCount impact { score lostPairs detourPairs } } }",
                new { nodeId },
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty("meshNodeBridge");
        }
        async Task<JsonElement> Ready(Guid nodeId)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(token))
            {
                var report = await Read(nodeId);
                if (report.ValueKind != JsonValueKind.Null)
                {
                    return report;
                }
            }
            throw new InvalidOperationException();
        }
        Assert.Equal(JsonValueKind.Null, (await Read(bId)).ValueKind);
        var report = await Ready(bId);
        Assert.Equal(3, report.GetProperty("nodeCount").GetInt32());
        Assert.Equal(2, report.GetProperty("edgeCount").GetInt32());
        Assert.Equal(.5, report.GetProperty("impact").GetProperty("score").GetDouble());
        Assert.Equal(1, report.GetProperty("impact").GetProperty("lostPairs").GetInt64());
        Assert.Equal(0, (await Read(aId)).GetProperty("impact").GetProperty("score").GetDouble());
        Assert.Equal(
            JsonValueKind.Null,
            (await Read(Guid.NewGuid())).GetProperty("impact").ValueKind
        );
        var key = Convert.ToHexStringLower(a.PublicKey.AsSpan());
        await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token);
        Assert.Equal(JsonValueKind.Null, (await Read(bId)).ValueKind);
        var updated = await Ready(bId);
        Assert.Equal(1, updated.GetProperty("edgeCount").GetInt32());
        Assert.Equal(0, updated.GetProperty("impact").GetProperty("lostPairs").GetInt64());
        Assert.Equal(JsonValueKind.Null, (await Read(aId)).GetProperty("impact").ValueKind);
    }

    [PathPgmqTheory]
    [InlineData("Regional")]
    [InlineData("Partition")]
    [InlineData("LongLink")]
    [InlineData("Lithuania")]
    public async Task Bridge_scenario_phases_use_actual_admitted_edges(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        // The Lithuania scenario uses local time to place the rover and schedule
        // traffic. Keep it near Kaunas so it does not depend on Elektrėnai alone.
        var at = new DateTimeOffset(2026, 11, 2, 4, 15, 0, TimeSpan.Zero);
        using var run = new NetworkScenario(new() { Scenario = scenario, StartAt = at });
        var receiver = new ReportReceiver(database, Options.Create(database.Options));
        var observers = run.Observers;
        foreach (var scheduled in run.Schedule(at, token).Where(s => s.Status == null))
        {
            var source = observers[scheduled.ObserverIndex];
            await receiver.ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. ObserverReports.Packet(source, scheduled.Raw, scheduled.Timestamp!.Value)],
                    $"meshcore/TST/{source.PublicKey}/packets",
                    "ws://synthetic.invalid/mqtt",
                    at + scheduled.Delay
                ),
                token
            );
            await using var work = database.CreateDbContext();
            var processor = CreateProcessor(database, work);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        }
        await using var db = database.CreateDbContext();
        var names = await db.MeshNodes.ToDictionaryAsync(n => n.Id, n => n.Name, token);
        var reads = new PathEvidenceManager(database, database.Policy);
        var start = Instant.FromDateTimeOffset(at);
        foreach (var phase in new[] { 0, 1, 2 })
        {
            var from = start + Duration.FromSeconds(20 * phase);
            var (graph, _) = await reads.ReadGraphAsync(
                from,
                from + Duration.FromSeconds(20),
                NodeLifecycleConfiguration.Read(_ => null),
                token
            );
            var scores = graph.Measure(token);
            var edges = graph.Edges.Select(e => $"{names[e.From]}>{names[e.To]}").Order().ToArray();
            var byName = scores.ToDictionary(s => names[s.Key]!, s => s.Value);
            if (scenario == "Lithuania")
            {
                // Elektrėnai's radio is off in this phase, so it has no edges and no
                // impact entry; the remaining phases still measure its lost pairs.
                if (phase == 1)
                {
                    Assert.DoesNotContain("Elektrėnai", byName.Keys);
                }
                else
                {
                    Assert.Equal(0, byName["Elektrėnai"].LostPairs);
                    Assert.True(byName["Elektrėnai"].DetourPairs > 0);
                }
                Assert.True(byName["Kaunas"].LostPairs > 0);
                Assert.Equal(phase != 1, edges.Contains("Kaunas>Elektrėnai"));
                Assert.True(byName["Širvintos"].Score > 0);
                Assert.Equal(phase == 1, byName["Širvintos"].LostPairs > 0);
                continue;
            }
            Assert.Equal(new[] { "city", "coast", "east", "west" }, byName.Keys.Order());
            Assert.DoesNotContain("west>east", edges);
            var longLink = scenario == "LongLink" && phase == 1;
            Assert.Equal(longLink, edges.Contains("east>west"));
            Assert.Equal(longLink, edges.Contains("east>city"));
            Assert.Equal(
                longLink ? 5
                    : phase == 0 ? 1
                    : 3,
                byName["east"].LostPairs
            );
            Assert.Equal(
                longLink ? .275
                    : phase == 0 ? .05
                    : .15,
                byName["east"].Score,
                8
            );
            Assert.Equal(phase == 2 || longLink ? 0 : 1, byName["west"].LostPairs);
        }
        if (scenario is "Regional" or "Partition")
        {
            // The simulation's bridge never advertises. Introduce it independently, after measuring the gap.
            using var bridge = AdvertSigningKey.ImportSeed(
                SHA256.HashData("Pulsas.TrafficGenerator/network/v1/bridge"u8)
            );
            Assert.False(
                await db.MeshNodes.AnyAsync(n => n.PublicKey == bridge.PublicKey.ToArray(), token)
            );
            var intro = at.AddSeconds(65);
            foreach (var seed in new[] { 4, 5 })
            {
                using var observer = AdvertSigningKey.ImportSeed(
                    Convert.FromHexString(seed.ToString("x64"))
                );
                await ReceiveAndProcessAsync(
                    database,
                    observer,
                    SignedAdvert(bridge, intro),
                    intro,
                    token
                );
            }
            var bridgeId = await ReadNodeIdAsync(database, bridge, token);
            var (identified, _) = await reads.ReadGraphAsync(
                start,
                start + Duration.FromSeconds(70),
                NodeLifecycleConfiguration.Read(_ => null),
                token
            );
            var score = identified.Measure(token)[bridgeId];
            Assert.True(score.LostPairs > 0);
            Assert.True(score.Score > 0);
            Assert.Equal(0, score.DetourPairs);
            var (during, _) = await reads.ReadGraphAsync(
                start + Duration.FromSeconds(20),
                start + Duration.FromSeconds(40),
                NodeLifecycleConfiguration.Read(_ => null),
                token
            );
            Assert.Equal(scenario == "Regional", during.Edges.Any(e => e.To == bridgeId));
        }
    }
}
