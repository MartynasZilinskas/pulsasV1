using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.Gateway.ApiService;
using Pulsas.PacketProcessing.Core.Geography;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Receptions;
using Xunit;

namespace Pulsas.Worker.Tests;

public class BoundaryCatalogueTests : IDisposable
{
    private readonly string directory;
    private readonly string manifest;
    private readonly string east;
    private readonly string west;

    public BoundaryCatalogueTests()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Pulsas.slnx")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        directory = Path.Combine(root.FullName, ".tmp", $"catalogue-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        manifest = Path.Combine(directory, "catalogue.json");
        east = Path.Combine(directory, "east.geojson");
        west = Path.Combine(directory, "west.geojson");
        File.WriteAllText(
            manifest,
            """
            {
              "files": ["west.geojson"],
              "territories": {
                "KUN": {"name":"West","country":"LT","geoJsonAreaId":"A"},
                "VNO": {"name":"East","country":"LT","geoJsonAreaId":"B","border_file":"east.geojson"},
                "PLQ": {"name":"Coast","country":"LT","geoJsonAreaId":null},
                "SQQ": {"name":"North","country":"LT","geoJsonAreaId":null},
                "other-code": {"name":"New","country":"LT","geoJsonAreaId":null}
              },
              "scopes": {"#west":{"geoJsonAreaId":"A"},"#alias":{"geoJsonAreaId":"A"}}
            }
            """
        );
        DivideAt(24);
    }

    private void DivideAt(int longitude)
    {
        File.WriteAllText(west, Rectangle("A", 22, longitude));
        File.WriteAllText(east, Rectangle("B", longitude, 26));
    }

    private static string Rectangle(string code, int left, int right) =>
        $$$"""
            {"type":"FeatureCollection","features":[{"type":"Feature","id":"{{{code}}}",
            "properties":{"name":"Area {{{code}}}","level":"macroregion","parent":null},
            "geometry":{"type":"Polygon","coordinates":[[[{{{left}}},54],[{{{right}}},54],[{{{right}}},56],[{{{left}}},56],[{{{left}}},54]]]}}]}
            """;

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void Rejects_duplicate_or_invalid_areas_and_overlapping_assignments()
    {
        File.WriteAllText(east, Rectangle("A", 24, 26));
        Assert.Contains(
            "Duplicate area A",
            Assert.Throws<InvalidDataException>(() => BoundaryCatalogue.Load(manifest)).Message
        );
        File.WriteAllText(east, Rectangle("B", 23, 26));
        Assert.Contains(
            "overlap",
            Assert.Throws<InvalidDataException>(() => BoundaryCatalogue.Load(manifest)).Message
        );
        foreach (
            var invalid in new[]
            {
                Rectangle("B", 24, 181),
                Rectangle("B", 24, 24),
                Rectangle("B", 24, 26).Replace("[24,54]]]", "[25,54]]]"),
                Rectangle("B", 24, 26).Replace("[26,54]", "[26,54,1]"),
                Rectangle("B", 24, 26).Replace("Area B", " "),
                Rectangle("B", 24, 26).Replace("null", "\"B\""),
            }
        )
        {
            File.WriteAllText(east, invalid);
            Assert.Contains(
                "B",
                Assert.Throws<InvalidDataException>(() => BoundaryCatalogue.Load(manifest)).Message
            );
        }
    }

    [Fact]
    public async Task Gateway_revalidates_both_properties_and_geometry_without_graphql()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var original = await Request(null, HttpStatusCode.OK, "Area A", 24, ct);
        await Request(original, HttpStatusCode.NotModified, "Area A", 24, ct);
        File.WriteAllText(west, Rectangle("A", 22, 24).Replace("Area A", "Renamed"));
        var renamed = await Request(original, HttpStatusCode.OK, "Renamed", 24, ct);
        Assert.NotEqual(original, renamed);
        File.WriteAllText(west, Rectangle("A", 22, 23).Replace("Area A", "Renamed"));
        Assert.NotEqual(renamed, await Request(renamed, HttpStatusCode.OK, "Renamed", 23, ct));
    }

    private async Task<EntityTagHeaderValue> Request(
        EntityTagHeaderValue? tag,
        HttpStatusCode status,
        string name,
        int right,
        CancellationToken cancellationToken
    )
    {
        await using var app = GatewayApplication.Build(new(), builder =>
        {
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["GeographyCatalogue"] = manifest }
            );
        });
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync(cancellationToken);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (tag is not null)
        {
            http.DefaultRequestHeaders.IfNoneMatch.Add(tag);
        }
        using var response = await http.GetAsync("/geography/areas.geojson", cancellationToken);
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Public);
        Assert.NotNull(response.Headers.ETag);
        var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (status == HttpStatusCode.NotModified)
        {
            Assert.Empty(body);
            Assert.Equal(tag, response.Headers.ETag);
        }
        else
        {
            Assert.Equal("application/geo+json", response.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(body);
            var features = doc.RootElement.GetProperty("features");
            Assert.Equal(2, features.GetArrayLength());
            Assert.Equal(
                name,
                features[0].GetProperty("properties").GetProperty("name").GetString()
            );
            Assert.Equal(
                right,
                features[0].GetProperty("geometry").GetProperty("coordinates")[0][1][0].GetInt32()
            );
            Assert.Equal(
                "A",
                doc.RootElement.GetProperty("associations")
                    .GetProperty("scopes")
                    .GetProperty("#alias")
                    .GetString()
            );
        }
        return response.Headers.ETag;
    }

    private class Factory(GeographyDatabase fixture) : IDbContextFactory<TrackingDbContext>
    {
        public TrackingDbContext CreateDbContext() => fixture.CreateDbContext();
    }

    [GeographyFact]
    public async Task Reload_preserves_history_and_observer_territory_while_reassigning_nodes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var fixture = new GeographyDatabase();
        await fixture.InitializeAsync();
        try
        {
            await using var db = fixture.CreateDbContext();
            var old = await db.Regions.SingleAsync(r => r.Code == "KUN", ct);
            old.Shape = null;
            var node = new MeshNode
            {
                Id = Guid.NewGuid(),
                PublicKey = RandomNumberGenerator.GetBytes(32),
                Location = new Point(23.5, 55) { SRID = 4326 },
            };
            var edge = new MeshNode
            {
                Id = Guid.NewGuid(),
                PublicKey = RandomNumberGenerator.GetBytes(32),
                Location = new Point(24, 55) { SRID = 4326 },
            };
            var observer = new StoredObserver
            {
                Id = Guid.NewGuid(),
                PublicKey = node.PublicKey,
                StatusRegionCode = "VNO",
            };
            var reception = new MeshPacketReception
            {
                Id = Guid.NewGuid(),
                Observer = observer,
                RegionCode = old.Code,
                Broker = new StoredBroker
                {
                    Id = Guid.NewGuid(),
                    Name = "test",
                    Endpoint = "mqtt://test",
                },
                ArrivedAt = SystemClock.Instance.GetCurrentInstant(),
            };
            db.AddRange(node, edge, reception);
            await db.SaveChangesAsync(ct);
            var factory = new Factory(fixture);
            var registry = new NodeRegistryReadManager(factory);
            var reads = new ReceptionReadManager(factory, new());
            async Task<int> Import()
            {
                await using var writer = fixture.CreateDbContext();
                var result = await new BoundaryImportManager(
                    writer,
                    SystemClock.Instance
                ).ApplyAsync(new(manifest), ct);
                return result.Match(
                    left: error => throw new InvalidDataException(error.Message),
                    right: success => success.ChangedTerritories
                );
            }
            async Task Check(string? location)
            {
                var row = Assert.Single(await registry.ReadByIdsAsync([node.Id], ct));
                Assert.Equal(location, row.RegionCode);
                Assert.True(row.ActsAsObserver);
                var status = Assert.Single(
                    await reads.ReadObserversAsync(null, null, null, 10, null, ct)
                );
                Assert.Equal("VNO", status.StatusRegionCode);
                Assert.Equal(
                    old.Id,
                    await db
                        .MeshPacketReceptions.AsNoTracking()
                        .Select(r => r.Region.Id)
                        .SingleAsync(ct)
                );
            }
            Assert.Equal(5, await Import());
            Assert.Equal(0, await Import());
            await Check("KUN");
            Assert.Equal(
                "KUN",
                Assert.Single(await registry.ReadByIdsAsync([edge.Id], ct)).RegionCode
            );
            DivideAt(23);
            File.Delete(east);
            Assert.Contains(
                "VNO",
                (await Assert.ThrowsAsync<InvalidDataException>(Import)).Message
            );
            await Check("KUN");
            DivideAt(23);
            Assert.Equal(2, await Import());
            await Check("VNO");
            var text = File.ReadAllText(manifest);
            File.WriteAllText(manifest, text.Replace("\"VNO\":", "\"renamed\":"));
            await Assert.ThrowsAsync<InvalidDataException>(Import);
            await Check("VNO");
            File.WriteAllText(
                manifest,
                text.Replace("\"geoJsonAreaId\":\"B\"", "\"geoJsonAreaId\":null")
            );
            Assert.Equal(1, await Import());
            await Check(null);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
