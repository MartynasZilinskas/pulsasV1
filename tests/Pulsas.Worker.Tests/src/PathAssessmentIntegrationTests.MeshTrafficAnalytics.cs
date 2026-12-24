using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence.Scopes;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Mesh_traffic_analytics_preserves_cross_hour_and_path_identity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var a = AdvertSigningKey.Generate();
        using var b = AdvertSigningKey.Generate();
        var to = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var at = to.AddHours(-6);
        var first = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], [0x11])
        );
        var variant = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], [0x22, 0x33], 2)
        );
        var id = await ReceiveAndProcessAsync(database, a, first, at, token);
        await ReceiveAndProcessAsync(database, b, first, at.AddHours(2), token);
        var branch = await ReceiveAndProcessAsync(database, a, variant, at.AddHours(3), token);
        await ReceiveAndProcessAsync(database, a, variant, to.AddDays(-3), token);
        await ReceiveAndProcessAsync(database, b, first, to.AddDays(-15), token);

        await using var db = database.CreateDbContext();
        var observer = await db
            .MeshPacketReceptions.Where(r => r.Id == id)
            .Select(r => r.ObserverId)
            .SingleAsync(token);
        await SeedObserverRegionsAsync(database, token, ["ALT"]);
        await db
            .MeshPacketReceptions.Where(r => r.Id == branch)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.RegionCode, "ALT"), token);
        await db
            .Observers.Where(o => o.Id == observer)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.Name, "Station A"), token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        const string query = $$"""
            query ($from: Instant!, $to: Instant!, $filter: MeshTrafficFilterInput) {
              meshTrafficSummary(from:$from,to:$to,filter:$filter) {
                receptionCount wirePacketCount sharedPayloadCount activeObserverCount activeRegionCount
              }
              meshTrafficTrend(from:$from,to:$to,filter:$filter) { {{TrendFields}} }
            }
            """;
        async Task<JsonElement> Read(string document, DateTimeOffset end, object? filter = null)
        {
            var result = await PostTrafficQueryAsync(
                client,
                document,
                to.AddDays(-1),
                end,
                filter,
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data");
        }

        var heard = await Read(query, at.AddHours(3));
        var summary = heard.GetProperty("meshTrafficSummary");
        Assert.Equal(2, summary.GetProperty("receptionCount").GetInt64());
        Assert.Equal(2, summary.GetProperty("activeObserverCount").GetInt64());
        Assert.Equal(1, summary.GetProperty("wirePacketCount").GetInt64());
        Assert.Equal(1, summary.GetProperty("sharedPayloadCount").GetInt64());
        Assert.Equal(
            2,
            heard
                .GetProperty("meshTrafficTrend")
                .GetProperty("buckets")
                .EnumerateArray()
                .Count(b => b.GetProperty("wirePacketCount").GetInt64() == 1)
        );
        var branched = (await Read(query, to)).GetProperty("meshTrafficSummary");
        Assert.Equal(3, branched.GetProperty("receptionCount").GetInt64());
        Assert.Equal(2, branched.GetProperty("wirePacketCount").GetInt64());
        Assert.Equal(1, branched.GetProperty("sharedPayloadCount").GetInt64());
        Assert.Equal(2, branched.GetProperty("activeRegionCount").GetInt64());
        if (Environment.GetEnvironmentVariable("PULSAS_TRAFFIC_WEB_SMOKE") == "1")
        {
            await RunWebSmokeAsync(
                gateway.Urls.Single(),
                "traffic-live-smoke.mjs",
                observer,
                token
            );
        }

        async Task Add(MeshCorePacket packet) =>
            await ReceiveAndProcessAsync(database, a, PacketCodec.Encode(packet), at, token);
        await Add(PacketCodec.Create(RouteType.Direct, PacketType.Trace, [9]));
        await Add(PacketCodec.Create(RouteType.Flood, PacketType.Trace, [9], [1, 2]));
        await Add(
            PacketCodec.Create(
                RouteType.TransportDirect,
                PacketType.RawCustom,
                [8],
                [1, 2, 3, 4],
                2,
                [0xab, 0xcd, 0, 0]
            )
        );
        await Add(
            PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.RawCustom,
                [7],
                [],
                1,
                [0, 0, 0, 1]
            )
        );
        await Add(
            PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.RawCustom,
                [6],
                [1, 2, 3],
                3,
                [1, 2, 0, 0]
            )
        );
        await ReceiveAndProcessAsync(database, a, [first[0], 0xc0, 1], at, token);
        await ReceiveAndProcessAsync(database, a, [(byte)(first[0] | 0x80), 1, 0x11, 1], at, token);
        var scoped = await db.MeshPackets.SingleAsync(p => p.PathPrefixWidth == 3, token);
        scoped.Scope = new TransportScope { Id = Guid.CreateVersion7(), Name = "#test" };
        scoped.ScopeResolutionStatus = ScopeResolutionStatus.Matched;
        await db.SaveChangesAsync(token);
        async Task<JsonElement> Routing(object? filter = null) =>
            (await Read(RoutingQuery, to, filter))
                .GetProperty("meshTrafficDistributions")
                .GetProperty("routing");
        var all = await Routing();
        var scopes = all.GetProperty("scopeCounts")
            .EnumerateArray()
            .ToDictionary(
                s => s.GetProperty("kind").GetString()!,
                s => s.GetProperty("count").GetInt64()
            );
        Assert.Equal(1, scopes["PUBLIC"]);
        Assert.Equal(1, scopes["UNRESOLVED"]);
        Assert.Equal(8, scopes["UNSCOPED"]);
        var paths = all.GetProperty("pathCounts")
            .EnumerateArray()
            .Select(p =>
                (
                    p.GetProperty("kind").GetString(),
                    p.GetProperty("length").Deserialize<int?>(),
                    p.GetProperty("widthBytes").Deserialize<int?>(),
                    p.GetProperty("count").GetInt64()
                )
            )
            .ToArray();
        Assert.Contains(("TRACE_PROGRESS", 0, 1, 1L), paths);
        Assert.Contains(("TRACE_PROGRESS", 2, 1, 1L), paths);
        Assert.Contains(("EMPTY", 0, 1, 1L), paths);
        Assert.Contains(("DIRECT_REMAINING_ROUTE", 2, 2, 1L), paths);
        Assert.Contains(("UNKNOWN", null, null, 2L), paths);
        Assert.Contains(("FLOOD_HISTORY", 1, 3, 1L), paths);
        Assert.Contains(("FLOOD_HISTORY", 1, 1, 2L), paths);
        var filtered = await Routing(
            new
            {
                observerIds = new[] { observer },
                regionCodes = new[] { "TST" },
                packetTypes = new[] { "TRACE" },
            }
        );
        Assert.Equal(2, filtered.GetProperty("pathCounts").GetArrayLength());
        Assert.All(filtered.GetProperty("pathCounts").EnumerateArray(), r =>
            Assert.Equal("TRACE_PROGRESS", r.GetProperty("kind").GetString())
        );
        Assert.Empty(
            (await Routing(new { regionCodes = new[] { "OTHER" } }))
                .GetProperty("pathCounts")
                .EnumerateArray()
        );
        scoped.Scope.Name = "private";
        await db.SaveChangesAsync(token);
        var hidden = await Routing();
        Assert.DoesNotContain("private", hidden.ToString());
        Assert.DoesNotContain(hidden.GetProperty("scopeCounts").EnumerateArray(), r =>
            r.GetProperty("kind").GetString() == "PUBLIC"
        );
        Assert.Equal(
            2,
            Assert
                .Single(hidden.GetProperty("scopeCounts").EnumerateArray(), r =>
                    r.GetProperty("kind").GetString() == "UNRESOLVED"
                )
                .GetProperty("count")
                .GetInt64()
        );

        // Historical rows can lack a sequence or contain malformed prefixes. Neither is empty.
        var wire = await db.MeshPackets.SingleAsync(p => p.RawPacket == first, token);
        wire.PathPrefixes = null;
        scoped.PathPrefixes = ["bad"];
        await db.SaveChangesAsync(token);
        var historical = (await Routing()).GetProperty("pathCounts").EnumerateArray().ToArray();
        Assert.Equal(
            5,
            Assert
                .Single(historical, p => p.GetProperty("kind").GetString() == "UNKNOWN")
                .GetProperty("count")
                .GetInt64()
        );
        Assert.Equal(
            1,
            Assert
                .Single(historical, p => p.GetProperty("kind").GetString() == "EMPTY")
                .GetProperty("count")
                .GetInt64()
        );
        await gateway.StopAsync(token);
    }
}
