using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using NodaTime.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Scopes;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Repeater_traffic_uses_distinct_payloads_and_matching_drill_down()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var at = DateTimeOffset
            .FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            .AddHours(-1);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        var two = relay.PublicKey.AsSpan(..2).ToArray();
        var forwarded = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.GroupText,
                [1, 2],
                two,
                2,
                [0xbe, 0xef, 0, 0]
            )
        );
        var one = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.GroupText, [3, 4], two.AsSpan(..1))
        );
        var first = await ReceiveAndProcessAsync(
            database,
            observer,
            forwarded,
            at.AddMinutes(1),
            token
        );
        var second = await ReceiveAndProcessAsync(
            database,
            observer,
            forwarded,
            at.AddMinutes(2),
            token
        );
        await ReceiveAndProcessAsync(database, observer, one, at.AddMinutes(3), token);
        // The same content in another scope and region must not inherit credit.
        var empty = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.GroupText, [1, 2])
        );
        var other = await ReceiveAndProcessAsync(
            database,
            observer,
            empty,
            at.AddMinutes(4),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.GroupText, [9, 9])),
            at.AddMinutes(5),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.Trace, [7, 7])),
            at.AddMinutes(6),
            token
        );
        await SeedObserverRegionsAsync(database, token, ["ALT"]);
        await using var db = database.CreateDbContext();
        await db
            .MeshPacketReceptions.Where(r => r.Id == other)
            .ExecuteUpdateAsync(update => update.SetProperty(r => r.RegionCode, "ALT"), token);
        var publicKey = relay.PublicKey.ToArray();
        var nodeId = await db
            .MeshNodes.Where(n => n.PublicKey == publicKey)
            .Select(n => n.Id)
            .SingleAsync(token);
        var from = Instant.FromDateTimeOffset(at);
        var to = from + Duration.FromHours(1);
        var reads = new RepeaterTrafficManager(database, database.Policy);
        var traffic = (await reads.ReadAsync(new(nodeId, from, to), token)).GetOrElse(() =>
            throw new InvalidOperationException()
        );
        Assert.Equal(1, traffic.Network.AttributedPayloadCount);
        Assert.Equal(2, traffic.Network.TotalPayloadCount);
        Assert.Equal(1, traffic.Network.CoveredPayloadCount);
        Assert.Equal(2, traffic.Network.ReceptionCount);
        Assert.Equal(1, traffic.Network.WirePacketCount);
        Assert.Equal(2, traffic.Network.FirstHopCount);
        Assert.Equal(2, traffic.Network.LastHopCount);
        Assert.Equal(0, traffic.Network.IntermediateHopCount);
        Assert.Equal(
            traffic.Network with
            {
                Key = "TST",
            },
            traffic.Regions.Single(s => s.Key == "TST")
        );
        var alt = traffic.Regions.Single(s => s.Key == "ALT");
        Assert.Equal(0, alt.AttributedPayloadCount);
        Assert.Equal(1, alt.TotalPayloadCount);
        Assert.Equal(0, alt.CoveredPayloadCount);
        Assert.Equal(1, traffic.Scopes.Single(s => s.Key == "code:BEEF").AttributedPayloadCount);
        Assert.Equal(1, traffic.Scopes.Single(s => s.Key == "code:BEEF").TotalPayloadCount);
        Assert.Equal(2, traffic.Scopes.Single(s => s.Key == "unscoped").TotalPayloadCount);
        Assert.Equal(0, traffic.Scopes.Single(s => s.Key == "unscoped").AttributedPayloadCount);
        Assert.Equal(
            from + Duration.FromMinutes(2),
            traffic.Network.LastForwardedAt.GetOrElse(() => throw new InvalidOperationException())
        );
        var none = (
            await reads.ReadAsync(new(nodeId, from - Duration.FromDays(1), from), token)
        ).GetOrElse(() => throw new InvalidOperationException());
        Assert.Equal(0, none.Network.TotalPayloadCount);
        Assert.Equal(0, none.Network.ReceptionCount);
        Assert.Empty(none.Scopes);
        var commands = new TrafficReadInterceptor();
        await using var gateway = BuildTrafficGateway(database, commands);
        await StartLiveGatewayAsync(gateway, token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        var watch = Stopwatch.StartNew();
        var result = await PostGraphqlQueryAsync(
            client,
            """
            query ($id: ID!, $from: Instant!, $to: Instant!) {
              meshRepeaterTraffic(nodeId: $id, from: $from, to: $to) {
                network { attributedPayloadCount totalPayloadCount coveredPayloadCount }
                regions { key receptionCount }
                scopes { key attributedPayloadCount totalPayloadCount }
              }
            }
            """,
            new
            {
                id = nodeId,
                from = InstantPattern.ExtendedIso.Format(from),
                to = InstantPattern.ExtendedIso.Format(to),
            },
            token
        );
        output.WriteLine(
            $"Repeater traffic: {commands.Count} reads, {watch.Elapsed.TotalMilliseconds:F2} ms HTTP"
        );
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var network = result
            .GetProperty("data")
            .GetProperty("meshRepeaterTraffic")
            .GetProperty("network");
        Assert.Equal(1, network.GetProperty("attributedPayloadCount").GetInt64());
        Assert.Equal(2, network.GetProperty("totalPayloadCount").GetInt64());
        var detail = await PostGraphqlQueryAsync(
            client,
            """
            query ($filter: MeshPacketReceptionFilterInput!) {
              meshPacketGroups(first: 1, filter: $filter) { edges { node { ... on MeshPacketGroup { id summary { receptionCount } full: summary(scope: FULL) { receptionCount } } } } pageInfo { hasNextPage } }
              meshPacketReceptions(first: 2, filter: $filter) {
                edges { node { id } }
                pageInfo { hasNextPage }
              }
            }
            """,
            new
            {
                filter = new
                {
                    arrivedFrom = InstantPattern.ExtendedIso.Format(from),
                    arrivedTo = InstantPattern.ExtendedIso.Format(to),
                    forwarding = new
                    {
                        nodeId,
                        kind = "NON_ADVERT",
                        scopeKey = "code:BEEF",
                    },
                },
            },
            token
        );
        Assert.False(detail.TryGetProperty("errors", out _), detail.ToString());
        var data = detail.GetProperty("data");
        foreach (var connection in new[] { "meshPacketGroups", "meshPacketReceptions" })
        {
            Assert.False(
                data.GetProperty(connection)
                    .GetProperty("pageInfo")
                    .GetProperty("hasNextPage")
                    .GetBoolean()
            );
        }
        var group = Assert
            .Single(data.GetProperty("meshPacketGroups").GetProperty("edges").EnumerateArray())
            .GetProperty("node");
        Assert.Equal(2, group.GetProperty("summary").GetProperty("receptionCount").GetInt64());
        Assert.Equal(3, group.GetProperty("full").GetProperty("receptionCount").GetInt64());
        foreach (
            var edge in data.GetProperty("meshPacketReceptions")
                .GetProperty("edges")
                .EnumerateArray()
        )
        {
            var assessment = await PostGraphqlQueryAsync(
                client,
                """
                query ($id: ID!) {
                  meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                    pathAssessment { hops { selectedCandidate { nodeId } } }
                  } }
                }
                """,
                new { id = edge.GetProperty("node").GetProperty("id").GetGuid() },
                token
            );
            Assert.False(assessment.TryGetProperty("errors", out _), assessment.ToString());
            var hops = assessment
                .GetProperty("data")
                .GetProperty("meshPacketReceptionById")
                .GetProperty("pathAssessment")
                .GetProperty("hops");
            Assert.Equal(
                nodeId,
                hops[0].GetProperty("selectedCandidate").GetProperty("nodeId").GetGuid()
            );
        }
        Assert.Equal(
            new[] { second, first },
            data.GetProperty("meshPacketReceptions")
                .GetProperty("edges")
                .EnumerateArray()
                .Select(e => e.GetProperty("node").GetProperty("id").GetGuid())
        );
        object Filter(string? scopeKey, string kind = "NON_ADVERT") =>
            new
            {
                arrivedFrom = InstantPattern.ExtendedIso.Format(from),
                arrivedTo = InstantPattern.ExtendedIso.Format(to),
                forwarding = new
                {
                    nodeId,
                    kind,
                    scopeKey,
                },
            };
        Task<JsonElement> Page(
            string? scopeKey,
            string? cursor = null,
            string kind = "NON_ADVERT"
        ) =>
            PostGraphqlQueryAsync(
                client,
                """
                query ($filter: MeshPacketReceptionFilterInput!, $cursor: Cursor) {
                  meshPacketReceptions(first: 1, after: $cursor, filter: $filter) { edges { node { id } cursor } }
                }
                """,
                new { filter = Filter(scopeKey, kind), cursor },
                token
            );
        static JsonElement.ArrayEnumerator Edges(JsonElement response) =>
            response
                .GetProperty("data")
                .GetProperty("meshPacketReceptions")
                .GetProperty("edges")
                .EnumerateArray();
        var cursor = Assert.Single(Edges(await Page(null))).GetProperty("cursor").GetString();
        Assert.Equal(
            first,
            Assert
                .Single(Edges(await Page(null, cursor)))
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid()
        );
        Assert.True((await Page("unscoped", cursor)).TryGetProperty("errors", out _));
        Assert.True((await Page("private")).TryGetProperty("errors", out _));
        Assert.Empty(Edges(await Page(null, kind: "ADVERT")));
        Assert.Empty(Edges(await Page("unscoped")));
        var histograms = await PostGraphqlQueryAsync(
            client,
            """
            query ($filter: MeshPacketReceptionFilterInput!) {
              rx: meshPacketReceptionHistogram(filter: $filter, window: HISTORICAL) { buckets { count } }
              groups: meshPacketGroupHistogram(filter: $filter, window: HISTORICAL) { buckets { count } }
            }
            """,
            new { filter = Filter(null) },
            token
        );
        Assert.False(histograms.TryGetProperty("errors", out _), histograms.ToString());
        long Count(string key) =>
            histograms
                .GetProperty("data")
                .GetProperty(key)
                .GetProperty("buckets")
                .EnumerateArray()
                .Sum(b => b.GetProperty("count").GetInt64());
        Assert.Equal(1, Count("groups"));
        Assert.Equal(2, Count("rx"));

        var frame = await db.MeshPackets.SingleAsync(p => p.RawPacket == forwarded, token);
        frame.Scope = new TransportScope { Id = Guid.CreateVersion7(), Name = "#lt" };
        frame.ScopeResolutionStatus = ScopeResolutionStatus.Matched;
        await db.SaveChangesAsync(token);
        var scoped = (await reads.ReadAsync(new(nodeId, from, to), token)).GetOrElse(() =>
            throw new InvalidOperationException()
        );
        Assert.Equal(1, scoped.Scopes.Single(s => s.Key == "#lt").AttributedPayloadCount);
        Assert.Single(Edges(await Page("#lt")));
        Assert.Empty(Edges(await Page("code:BEEF")));
        if (Environment.GetEnvironmentVariable("PULSAS_REPEATER_WEB_SMOKE") == "1")
        {
            await RunWebSmokeAsync(gateway.Urls.Single(), "repeater-live-smoke.mjs", nodeId, token);
        }
        await gateway.StopAsync(token);
    }
}
