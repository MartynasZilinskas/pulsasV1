using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Pulsas.TrafficGenerator;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IReportIngestionManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Observer_backfill_only_adds_missing_identities_once()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await using var db = database.CreateDbContext();
        using var key = AdvertSigningKey.Generate();
        var existing = NearKeyNode(key.PublicKey, 31, "Advertised");
        db.MeshNodes.Add(existing);
        var created = Instant.FromUtc(2026, 11, 12, 0, 0);
        foreach (var bytes in new[] { key.PublicKey.ToArray(), existing.PublicKey })
        {
            db.Observers.Add(
                new StoredObserver
                {
                    Id = Guid.CreateVersion7(),
                    PublicKey = bytes,
                    CreatedAt = created,
                    ModifiedAt = created,
                    Name = "Reported",
                }
            );
        }
        await db.SaveChangesAsync(token);
        await ObserverNodes.BackfillAsync(db, token);
        var added = await db.MeshNodes.SingleAsync(
            n => n.SourceType == MeshNodeSourceType.MqttBroker,
            token
        );
        Assert.Equal(key.PublicKey.ToArray(), added.PublicKey);
        Assert.Equal(created, added.CreatedAt);
        Assert.Null(added.Name);
        Assert.Null(added.AdvertMetadataTimestamp);
        await ObserverNodes.BackfillAsync(db, token);
        var nodes = await db.MeshNodes.AsNoTracking().ToListAsync(token);
        Assert.Equal(2, nodes.Count);
        Assert.Contains(nodes, n => n.Id == added.Id);
        Assert.Contains(nodes, n =>
            n.Id == existing.Id && n.Name == existing.Name && n.SourceType == existing.SourceType
        );
    }

    [PgmqFact]
    public async Task Historical_ingestion_and_replay_do_not_establish_presence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var observer = ObserverReports.CreateObservers(1, token)[0];
        var at = DateTimeOffset.UtcNow.AddDays(-30);
        var packet = PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2]);
        var bytes = ObserverReports.Packet(
            observer,
            Convert.ToHexStringLower(PacketCodec.Encode(packet)),
            at
        );
        foreach (var source in new[] { "historical-import", "replay" })
        {
            await using var db = database.CreateDbContext();
            var input = new IngestReportInput(
                Guid.NewGuid(),
                "ws://synthetic.invalid/mqtt",
                new(
                    [.. bytes],
                    new(
                        source,
                        "TST",
                        observer.PublicKey,
                        source == "replay" ? DateTimeOffset.UtcNow : at
                    )
                )
            );
            var result = await new ReportIngestionManager(
                db,
                SystemClock.Instance
            ).IngestReportAsync(input, token);
            Assert.True(
                result.Match(
                    left: _ => false,
                    right: value =>
                        source == "replay"
                            ? value is IngestReportResult.Duplicate
                            : value is IngestReportResult.Captured
                )
            );
        }
        await using var stored = database.CreateDbContext();
        Assert.Null((await stored.Observers.SingleAsync(token)).LastOnlineAt);
        Assert.Null((await stored.Brokers.SingleAsync(token)).LastOnlineAt);
        Assert.Single(await stored.MeshPacketReceptions.ToArrayAsync(token));
    }

    private const string ObserverMatchingNodeQuery = """
        query ($first: Int) {
          observers(first: $first) {
            edges {
              node {
                id
                publicKey
                name
                matchingNode {
                  id
                  publicKey
                  name
                  role
                }
              }
            }
          }
        }
        """;

    [PgmqFact]
    public async Task Observer_matching_node_requires_the_complete_key_and_latest_accepted_advert()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var bystander = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var observerKey = Convert.ToHexStringLower(observer.PublicKey.AsSpan());

        // Neighbours of the observer's identity that only share a leading prefix, or all but
        // the final byte, carry accepted advert metadata but are never the observer's key.
        await using (var seed = database.CreateDbContext())
        {
            seed.MeshNodes.AddRange(
                NearKeyNode(observer.PublicKey, 4, "near-four"),
                NearKeyNode(observer.PublicKey, 8, "near-eight"),
                NearKeyNode(observer.PublicKey, 16, "near-sixteen"),
                NearKeyNode(observer.PublicKey, 31, "near-last")
            );
            await seed.SaveChangesAsync(token);
        }

        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2])),
            at,
            token
        );
        await ReceiveAndProcessAsync(
            database,
            bystander,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [3, 4])),
            at,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            var stored = await db.Observers.SingleAsync(
                row => row.PublicKey == observer.PublicKey.ToArray(),
                token
            );
            stored.Name = "reporting-name";
            await db.SaveChangesAsync(token);
        }

        var nodeReads = 0;
        await using var gateway = BuildTrafficGateway(
            database,
            new TrafficReadInterceptor(command =>
            {
                if (command.CommandText.Contains("FROM node_information", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref nodeReads);
                }
            })
        );
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };

        // The observer is already reporting, but no verified advert has arrived yet.
        var unmatched = ObserverNode(await ReadObserversAsync(client, 10, token), observerKey);
        Assert.Equal("reporting-name", unmatched.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, unmatched.GetProperty("matchingNode").ValueKind);

        // A late advert for the already known reporting identity establishes the node.
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithName(observer, at.AddSeconds(1), NodeRole.Repeater, "advertised-name"),
            at.AddSeconds(2),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, observer, token);
        var matched = ObserverNode(await ReadObserversAsync(client, 10, token), observerKey);
        Assert.Equal("reporting-name", matched.GetProperty("name").GetString());
        AssertMatchingNode(matched, nodeId, observerKey, "advertised-name", "REPEATER");

        // A newer advert replaces the advertised role; the reporting name is independent.
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithName(observer, at.AddSeconds(2), NodeRole.RoomServer, "renamed"),
            at.AddSeconds(3),
            token
        );
        var changed = ObserverNode(await ReadObserversAsync(client, 10, token), observerKey);
        Assert.Equal("reporting-name", changed.GetProperty("name").GetString());
        AssertMatchingNode(changed, nodeId, observerKey, "renamed", "ROOM_SERVER");

        // An advert delivered after a newer one must not roll the advertised role back.
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithName(observer, at.AddSeconds(1), NodeRole.Client, "stale"),
            at.AddSeconds(4),
            token
        );
        var afterLate = ObserverNode(await ReadObserversAsync(client, 10, token), observerKey);
        AssertMatchingNode(afterLate, nodeId, observerKey, "renamed", "ROOM_SERVER");

        // The page resolves every observer's matching node in one batched read.
        var readsBeforePage = nodeReads;
        var observers = await ReadObserversAsync(client, 10, token);
        Assert.Equal(2, observers.GetProperty("edges").GetArrayLength());
        Assert.Equal(readsBeforePage + 1, nodeReads);
    }

    [PgmqFact]
    public async Task Observer_matching_node_ignores_rejected_adverts_and_unverified_metadata()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var forged = AdvertSigningKey.Generate();
        using var imported = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var forgedKey = Convert.ToHexStringLower(forged.PublicKey.AsSpan());
        var importedKey = Convert.ToHexStringLower(imported.PublicKey.AsSpan());

        var forgedAdvert = SignedAdvertWithName(forged, at, NodeRole.Repeater, "forged");
        forgedAdvert[^1] ^= 1;
        await ReceiveAndProcessAsync(database, forged, forgedAdvert, at, token);

        await using (var seed = database.CreateDbContext())
        {
            // A directory import carries an identity claim but no accepted observed advert.
            seed.MeshNodes.Add(
                new MeshNode
                {
                    Id = Guid.CreateVersion7(),
                    PublicKey = imported.PublicKey.ToArray(),
                    SourceType = MeshNodeSourceType.MeshCoreMap,
                    Name = "imported-name",
                    Role = NodeRole.RoomServer,
                }
            );
            await seed.SaveChangesAsync(token);
        }
        await ReceiveAndProcessAsync(
            database,
            imported,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [5, 6])),
            at,
            token
        );

        await using var db = database.CreateDbContext();
        var mqtt = await db.MeshNodes.SingleAsync(
            node => node.PublicKey == forged.PublicKey.ToArray(),
            token
        );
        Assert.Equal(MeshNodeSourceType.MqttBroker, mqtt.SourceType);
        Assert.Null(mqtt.AdvertMetadataTimestamp);
        Assert.Null(mqtt.Name);
        Assert.Null(mqtt.Role);
        Assert.True(
            await db.MeshNodes.AnyAsync(
                node => node.PublicKey == imported.PublicKey.ToArray(),
                token
            )
        );

        await using var gateway = BuildTrafficGateway(database, new TrafficReadInterceptor());
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };

        var observers = await ReadObserversAsync(client, 10, token);
        Assert.Equal(
            JsonValueKind.Null,
            ObserverNode(observers, forgedKey).GetProperty("matchingNode").ValueKind
        );
        Assert.Equal(
            JsonValueKind.Null,
            ObserverNode(observers, importedKey).GetProperty("matchingNode").ValueKind
        );
    }

    private static async Task<JsonElement> ReadObserversAsync(
        HttpClient client,
        int first,
        CancellationToken cancellationToken
    )
    {
        var response = await PostGraphqlQueryAsync(
            client,
            ObserverMatchingNodeQuery,
            new { first },
            cancellationToken
        );
        Assert.False(response.TryGetProperty("errors", out _), response.ToString());
        return response.GetProperty("data").GetProperty("observers");
    }

    private static JsonElement ObserverNode(JsonElement observers, string publicKey) =>
        Assert.Single(
            observers
                .GetProperty("edges")
                .EnumerateArray()
                .Select(edge => edge.GetProperty("node")),
            node => node.GetProperty("publicKey").GetString() == publicKey
        );

    private static void AssertMatchingNode(
        JsonElement observer,
        Guid nodeId,
        string publicKey,
        string name,
        string role
    )
    {
        var node = observer.GetProperty("matchingNode");
        Assert.Equal(nodeId.ToString(), node.GetProperty("id").GetString());
        Assert.Equal(publicKey, node.GetProperty("publicKey").GetString());
        Assert.Equal(name, node.GetProperty("name").GetString());
        Assert.Equal(role, node.GetProperty("role").GetString());
    }

    private static async Task<Guid> ReadNodeIdAsync(
        TestDatabase database,
        AdvertSigningKey key,
        CancellationToken cancellationToken
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .MeshNodes.Where(node => node.PublicKey == key.PublicKey.ToArray())
            .Select(node => node.Id)
            .SingleAsync(cancellationToken);
    }

    // A registry identity sharing only <paramref name="sharedBytes"/> leading key bytes.
    private static MeshNode NearKeyNode(
        System.Collections.Immutable.ImmutableArray<byte> key,
        int sharedBytes,
        string name
    )
    {
        var near = key.ToArray();
        for (var index = sharedBytes; index < near.Length; index++)
        {
            near[index] ^= 0xff;
        }
        return new MeshNode
        {
            Id = Guid.CreateVersion7(),
            PublicKey = near,
            SourceType = MeshNodeSourceType.ObservedAdvert,
            Name = name,
            Role = NodeRole.Repeater,
            AdvertMetadataTimestamp = 1,
        };
    }

    private static byte[] SignedAdvertWithName(
        AdvertSigningKey key,
        DateTimeOffset at,
        NodeRole role,
        string name
    ) =>
        AdvertAppDataCodec
            .Encode(new(role, Name: name))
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
}
