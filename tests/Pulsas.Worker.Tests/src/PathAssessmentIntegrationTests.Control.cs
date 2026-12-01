using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Cryptography;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Recorded_control_receptions_are_read_from_durable_ingestion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var pendingId = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            Convert.FromHexString("2E00A2AB"),
            pendingId,
            at.AddSeconds(3),
            token
        );
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
            Assert.Null(
                await worker.PacketContents.Select(row => row.PayloadFacts).SingleAsync(token)
            );
        }

        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string pendingQuery = """
            query ($id: ID!) { meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
              packet { __typename ... on MeshPacket { routeType payload { type } } }
            } } }
            """;
        var pending = await PostGraphqlQueryAsync(
            client,
            pendingQuery,
            new { id = pendingId },
            token
        );
        Assert.False(pending.TryGetProperty("errors", out _), pending.ToString());
        var pendingPacket = pending
            .GetProperty("data")
            .GetProperty("meshPacketReceptionById")
            .GetProperty("packet");
        Assert.Equal("MeshPacket", pendingPacket.GetProperty("__typename").GetString());
        Assert.Equal(JsonValueKind.Null, pendingPacket.GetProperty("payload").ValueKind);
        await using (var worker = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
        var requestId = await ReceiveAndProcessAsync(
            database,
            observer,
            Convert.FromHexString("2E0081043412DCEF"),
            at,
            token
        );
        var responseId = await ReceiveAndProcessAsync(
            database,
            observer,
            Convert.FromHexString("2E0092F73412DCEFAABBCCDDEEFF1234"),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            Convert.FromHexString("0E0012345678"),
            at.AddSeconds(2),
            token
        );

        var malformedId = await ReceiveAndProcessAsync(
            database,
            observer,
            Convert.FromHexString("2E0091003412DCEF"),
            at.AddSeconds(4),
            token
        );
        var query = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "fixtures",
                "graphql",
                "control-receptions.graphql"
            ),
            token
        );
        var result = await PostGraphqlQueryAsync(client, query, new { }, token);
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var nodes = result
            .GetProperty("data")
            .GetProperty("meshPacketReceptions")
            .GetProperty("edges")
            .EnumerateArray()
            .Select(edge => edge.GetProperty("node"))
            .ToArray();
        Assert.Equal(
            new[] { malformedId, pendingId, responseId, requestId },
            nodes.Select(node => node.GetProperty("id").GetGuid())
        );
        Assert.Equal(JsonValueKind.Null, Discovery(nodes[0]).ValueKind);
        Assert.Equal(
            "UNKNOWN",
            nodes[1].GetProperty("packet").GetProperty("payload").GetProperty("subtype").GetString()
        );
        Assert.Equal(JsonValueKind.Null, Discovery(nodes[1]).ValueKind);
        Assert.Equal(8.5, nodes[2].GetProperty("snr").GetDouble());
        var response = Discovery(nodes[2]);
        Assert.Equal("ControlDiscoveryResponse", response.GetProperty("__typename").GetString());
        Assert.Equal("aabbccddeeff1234", response.GetProperty("publicKeyPrefix").GetString());
        Assert.Equal(-2.25, response.GetProperty("reportedSnrDb").GetDouble());
        var request = Discovery(nodes[3]);
        Assert.Equal("ControlDiscoveryRequest", request.GetProperty("__typename").GetString());
        Assert.Equal(response.GetProperty("tag").GetInt64(), request.GetProperty("tag").GetInt64());
        Assert.Equal(JsonValueKind.Null, request.GetProperty("since").ValueKind);

        static JsonElement Discovery(JsonElement node) =>
            node.GetProperty("packet").GetProperty("payload").GetProperty("discovery");
    }
}
