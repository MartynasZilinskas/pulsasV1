using System.Data.Common;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NodaTime;
using NodaTime.Text;
using Npgsql;
using Pulsas.Gateway.ApiService;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.GraphQL;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Regions;
using Pulsas.Worker.ApiService.Configuration;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Live_receptions_follow_commits_and_share_the_query_filter_across_replicas()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using var first = BuildLiveGateway(database);
        await using var second = BuildLiveGateway(database);
        await StartLiveGatewayAsync(first, token);
        await StartLiveGatewayAsync(second, token);
        using var firstSocket = await OpenLiveSocketAsync(first, token);
        using var secondSocket = await OpenLiveSocketAsync(second, token);
        var at = DateTimeOffset.UtcNow;
        at = at.AddTicks(-(at.Ticks % 10));
        var filter = new
        {
            regionCodes = new[] { "TST" },
            arrivedFrom = InstantPattern.ExtendedIso.Format(Instant.FromDateTimeOffset(at)),
        };
        const string operation = """
            subscription ($filter: MeshPacketReceptionFilterInput) {
              meshPacketReceptionProcessed(filter: $filter) {
                id sharedPayloadId packet { ... on MeshPacket { id payload { type } } }
                pathAssessment { status }
              }
            }
            """;
        await SubscribeLiveAsync(first, firstSocket, "receive", operation, new { filter }, token);
        await SubscribeLiveAsync(second, secondSocket, "receive", operation, new { filter }, token);
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var raw = SignedAdvert(advertiser, at);
        var unselected = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            at.AddTicks(-10),
            token
        );
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, raw, receptionId, at, token);
        await ReceiveAsync(database, observer, raw, Guid.CreateVersion7(), at, token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);

        var pendingOne = NextLiveAsync(firstSocket, "receive", token);
        var pendingTwo = NextLiveAsync(secondSocket, "receive", token);
        await using (var worker = database.CreateDbContext())
        {
            await worker.Database.OpenConnectionAsync(token);
            await using var tx = await worker.Database.BeginTransactionAsync(token);
            await LiveNotifications.PublishAsync(
                worker,
                receptionId,
                LiveNotifications.ReceptionProcessed,
                receptionId.ToString("D"),
                token
            );
            await tx.RollbackAsync(token);
        }
        await using (var worker = database.CreateDbContext(new RejectNotification()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateProcessor(database, worker)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
        await using (var db = database.CreateDbContext())
        {
            Assert.False(
                await db.ReceptionPathAssessments.AnyAsync(
                    row => row.ReceptionId == receptionId,
                    token
                )
            );
        }
        await Assert.ThrowsAsync<TimeoutException>(() =>
            pendingOne.WaitAsync(TimeSpan.FromMilliseconds(150), token)
        );
        await ProcessLiveWorkAsync(database, database.Options.ContentQueue, token);
        var one = (await pendingOne).GetProperty("meshPacketReceptionProcessed");
        var two = (await pendingTwo).GetProperty("meshPacketReceptionProcessed");
        Assert.Equal(receptionId, one.GetProperty("id").GetGuid());
        Assert.Equal(one.ToString(), two.ToString());
        Assert.NotEqual(
            JsonValueKind.Null,
            one.GetProperty("packet").GetProperty("payload").ValueKind
        );
        Assert.NotEqual(JsonValueKind.Null, one.GetProperty("pathAssessment").ValueKind);

        var another = await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            at.AddSeconds(1),
            token
        );
        var update = (await NextLiveAsync(firstSocket, "receive", token)).GetProperty(
            "meshPacketReceptionProcessed"
        );
        Assert.Equal(another, update.GetProperty("id").GetGuid());
        var sharedPayloadId = one.GetProperty("sharedPayloadId").GetGuid();
        Assert.Equal(sharedPayloadId, update.GetProperty("sharedPayloadId").GetGuid());
        await using (var history = database.CreateDbContext())
        {
            Assert.Equal(
                sharedPayloadId,
                await history
                    .MeshPacketReceptions.Where(r => r.Id == receptionId)
                    .Select(r => r.Packet!.ContentId)
                    .SingleAsync(token)
            );
        }
        Assert.Equal(
            one.GetProperty("packet").GetProperty("id").GetGuid(),
            update.GetProperty("packet").GetProperty("id").GetGuid()
        );
        Assert.NotEqual(JsonValueKind.Null, update.GetProperty("pathAssessment").ValueKind);
        using var http = LiveHttpClient(first);
        var query = await PostGraphqlQueryAsync(
            http,
            """
            query ($filter: MeshPacketReceptionFilterInput) {
              meshPacketReceptions(filter: $filter) { edges { node { id } } }
            }
            """,
            new { filter },
            token
        );
        var ids = query
            .GetProperty("data")
            .GetProperty("meshPacketReceptions")
            .GetProperty("edges")
            .EnumerateArray()
            .Select(edge => edge.GetProperty("node").GetProperty("id").GetGuid())
            .ToArray();
        Assert.Equal(new[] { another, receptionId }, ids);
        Assert.DoesNotContain(unselected, ids);

        var noHandoff = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, [0xff], noHandoff, at.AddSeconds(2), token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
        var undecoded = (await NextLiveAsync(firstSocket, "receive", token)).GetProperty(
            "meshPacketReceptionProcessed"
        );
        Assert.Equal(noHandoff, undecoded.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, undecoded.GetProperty("sharedPayloadId").ValueKind);
        Assert.Equal(JsonValueKind.Null, undecoded.GetProperty("pathAssessment").ValueKind);

        var rejected = await ReceiveAndProcessAsync(
            database,
            observer,
            [0x11, 0, 0x42],
            at.AddSeconds(3),
            token
        );
        var rejection = (await NextLiveAsync(firstSocket, "receive", token)).GetProperty(
            "meshPacketReceptionProcessed"
        );
        Assert.Equal(rejected, rejection.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, rejection.GetProperty("pathAssessment").ValueKind);

        var opaque = raw.ToArray();
        opaque[0] |= 0x40;
        var opaqueId = await ReceiveAndProcessAsync(
            database,
            observer,
            opaque,
            at.AddSeconds(4),
            token
        );
        var opaqueEvent = (await NextLiveAsync(firstSocket, "receive", token)).GetProperty(
            "meshPacketReceptionProcessed"
        );
        Assert.Equal(opaqueId, opaqueEvent.GetProperty("id").GetGuid());
        Assert.NotEqual(JsonValueKind.Null, opaqueEvent.GetProperty("pathAssessment").ValueKind);
        await CloseLiveSocketAsync(firstSocket, token);
        await CloseLiveSocketAsync(secondSocket, token);
    }

    [PgmqFact]
    public async Task Live_node_registry_pages_and_reports_only_visible_node_changes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using (var db = database.CreateDbContext())
        {
            db.Regions.Add(
                new StoredRegion
                {
                    Id = Guid.NewGuid(),
                    Code = "LOC",
                    CountryCode = "LT",
                    Shape = (MultiPolygon)
                        new WKTReader().Read(
                            "SRID=4326;MULTIPOLYGON(((24 53,26 53,26 55,24 55,24 53)))"
                        ),
                }
            );
            await db.SaveChangesAsync(token);
        }
        await using var gateway = BuildLiveGateway(database);
        await using var replica = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        await StartLiveGatewayAsync(replica, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        await SubscribeLiveAsync(
            gateway,
            socket,
            "nodes",
            """
            subscription { meshNodeChanged { id name publicKey role sourceType hasAcceptedAdvert actsAsObserver advertPathPrefixWidth regionCode lastReceivedAt location { latitude longitude } lifecycle { advertAt state } } }
            """,
            null,
            token
        );
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        using var another = AdvertSigningKey.Generate();
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1])),
            at,
            token
        );
        var mqtt = await ReadNodeAsync();
        Assert.Equal("mqtt_broker", mqtt.GetProperty("sourceType").GetString());
        Assert.True(mqtt.GetProperty("actsAsObserver").GetBoolean());
        Assert.False(mqtt.GetProperty("hasAcceptedAdvert").GetBoolean());
        Assert.Equal(JsonValueKind.Null, mqtt.GetProperty("lastReceivedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, mqtt.GetProperty("role").ValueKind);
        Assert.Equal(JsonValueKind.Null, mqtt.GetProperty("location").ValueKind);
        await AdvertiseAsync(observer, at, "station", 54000000, 25000000);
        var promoted = await ReadNodeAsync();
        var stationId = mqtt.GetProperty("id").GetGuid();
        Assert.Equal(stationId, promoted.GetProperty("id").GetGuid());
        Assert.Equal("observed_advert", promoted.GetProperty("sourceType").GetString());
        Assert.True(promoted.GetProperty("hasAcceptedAdvert").GetBoolean());
        Assert.True(promoted.GetProperty("actsAsObserver").GetBoolean());
        Assert.Equal(JsonValueKind.Null, promoted.GetProperty("lifecycle").ValueKind);
        Assert.Equal(at, promoted.GetProperty("lastReceivedAt").GetDateTimeOffset());
        await AdvertiseAsync(advertiser, at, "first", 54000000, 25000000);
        var added = await ReadNodeAsync();
        Assert.Equal("ONE_BYTE", added.GetProperty("advertPathPrefixWidth").GetString());
        Assert.Equal("LOC", added.GetProperty("regionCode").GetString());
        Assert.Equal(54, added.GetProperty("location").GetProperty("latitude").GetDouble());
        Assert.Equal(25, added.GetProperty("location").GetProperty("longitude").GetDouble());
        var id = added.GetProperty("id").GetGuid();
        await AdvertiseAsync(advertiser, at.AddSeconds(2), "first", 54000000, 25000000);
        var refreshed = await ReadNodeAsync();
        Assert.Equal(id, refreshed.GetProperty("id").GetGuid());
        Assert.Equal(
            at.AddSeconds(2),
            refreshed.GetProperty("lifecycle").GetProperty("advertAt").GetDateTimeOffset()
        );
        await AdvertiseAsync(advertiser, at.AddSeconds(1), "stale", null, null, 2);
        await AdvertiseAsync(advertiser, at.AddSeconds(2), "first", 54000000, 25000000, 2);
        await AdvertiseAsync(advertiser, at.AddSeconds(3), "first", 54000000, 25000000, 3);
        var widthChange = await ReadNodeAsync();
        Assert.Equal(id, widthChange.GetProperty("id").GetGuid());
        Assert.Equal("THREE_BYTES", widthChange.GetProperty("advertPathPrefixWidth").GetString());
        await AdvertiseAsync(advertiser, at.AddSeconds(4), "moved", null, null, 2);
        var updated = await ReadNodeAsync();
        Assert.Equal("TWO_BYTES", updated.GetProperty("advertPathPrefixWidth").GetString());
        Assert.Equal(id, updated.GetProperty("id").GetGuid());
        Assert.Equal("moved", updated.GetProperty("name").GetString());
        Assert.NotEqual(JsonValueKind.Null, updated.GetProperty("location").ValueKind);
        await AdvertiseAsync(advertiser, at.AddSeconds(5), null, 0, 0, 2);
        var reset = await ReadNodeAsync();
        Assert.Equal(id, reset.GetProperty("id").GetGuid());
        Assert.Equal("moved", reset.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("location").ValueKind);
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("regionCode").ValueKind);
        await AdvertiseAsync(another, at.AddSeconds(5), "second", 54000000, 25000000);
        var otherId = (await ReadNodeAsync()).GetProperty("id").GetGuid();
        using var http = LiveHttpClient(gateway);
        using var replicaHttp = LiveHttpClient(replica);
        const string page = """
            query ($after: Cursor) { meshNodes(first: 1, after: $after) {
                edges { node { id name advertPathPrefixWidth regionCode } } pageInfo { endCursor hasNextPage }
            } }
            """;
        var found = new HashSet<Guid>();
        string? after = null;
        do
        {
            var result = await PostGraphqlQueryAsync(
                after is null ? http : replicaHttp,
                page,
                new { after },
                token
            );
            var connection = result.GetProperty("data").GetProperty("meshNodes");
            var node = Assert
                .Single(connection.GetProperty("edges").EnumerateArray())
                .GetProperty("node");
            var nodeId = node.GetProperty("id").GetGuid();
            Assert.True(found.Add(nodeId));
            Assert.Equal(nodeId == id ? null : "LOC", node.GetProperty("regionCode").GetString());
            Assert.Equal(
                nodeId == id ? "TWO_BYTES" : "ONE_BYTE",
                node.GetProperty("advertPathPrefixWidth").GetString()
            );
            var info = connection.GetProperty("pageInfo");
            after = info.GetProperty("hasNextPage").GetBoolean()
                ? info.GetProperty("endCursor").GetString()
                : null;
        } while (after is not null);
        Assert.True(found.SetEquals([id, otherId, stationId]));
        var tooLarge = await PostGraphqlQueryAsync(
            http,
            "{ meshNodes(first: 101) { edges { cursor } } }",
            new { },
            token
        );
        Assert.True(tooLarge.TryGetProperty("errors", out _), tooLarge.ToString());
        var lookup = await PostGraphqlQueryAsync(
            http,
            "query ($id: ID!) { meshNodeById(id: $id) { id name } }",
            new { id },
            token
        );
        Assert.Equal(
            "moved",
            lookup.GetProperty("data").GetProperty("meshNodeById").GetProperty("name").GetString()
        );
        await CloseLiveSocketAsync(socket, token);

        async Task<JsonElement> ReadNodeAsync() =>
            (await NextLiveAsync(socket, "nodes", token)).GetProperty("meshNodeChanged");

        Task<Guid> AdvertiseAsync(
            AdvertSigningKey key,
            DateTimeOffset now,
            string? name,
            int? latitude,
            int? longitude,
            int pathWidth = 1
        )
        {
            var app = AdvertAppDataCodec
                .Encode(new AdvertAppData(NodeRole.Repeater, latitude, longitude, Name: name))
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: bytes => bytes
                );
            var advert = AdvertCodec.CreateSigned(key, (uint)now.ToUnixTimeSeconds(), app.AsSpan());
            var encoded = AdvertCodec
                .Encode(advert)
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: bytes => bytes
                );
            return ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.Flood,
                        PacketType.Advert,
                        encoded.AsSpan(),
                        pathWidth: pathWidth
                    )
                ),
                now,
                token
            );
        }
    }

    [PgmqFact]
    public async Task Node_activity_counts_both_directions_and_pages_only_verified_adverts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var http = LiveHttpClient(gateway);
        using var relay = AdvertSigningKey.Generate();
        using var node = GenerateExcludingPrefix(relay.PublicKey[0]);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await ReceiveAndProcessAsync(database, node, SignedAdvert(relay, at), at, token);
        var receptions = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var signed = at.AddSeconds(i);
            var raw =
                i == 0
                    ? SignedAdvert(node, signed)
                    : SignedAdvertWithFirstHop(node, signed, [relay.PublicKey[0]]);
            receptions.Add(
                await ReceiveAndProcessAsync(
                    database,
                    i == 0 ? relay : observer,
                    raw,
                    signed.AddSeconds(10),
                    token
                )
            );
        }
        await using var db = database.CreateDbContext();
        var publicKey = node.PublicKey.ToArray();
        var id = await db
            .MeshNodes.Where(n => n.PublicKey == publicKey)
            .Select(n => n.Id)
            .SingleAsync(token);
        var peerId = await ReadNodeIdAsync(database, relay, token);
        var registry = await PostGraphqlQueryAsync(
            http,
            "{ meshNodes(first: 100) { edges { node { id lastReceivedAt } } } }",
            new { },
            token
        );
        var arrivals = registry
            .GetProperty("data")
            .GetProperty("meshNodes")
            .GetProperty("edges")
            .EnumerateArray()
            .Select(edge => edge.GetProperty("node"))
            .ToDictionary(n => n.GetProperty("id").GetGuid(), n => n.GetProperty("lastReceivedAt"));
        Assert.Equal(at.AddSeconds(15), arrivals[id].GetDateTimeOffset());
        Assert.Equal(at, arrivals[peerId].GetDateTimeOffset());
        var activity = await ActivityAsync(id);
        Assert.Equal(at.AddSeconds(10), activity.GetProperty("firstSeenAt").GetDateTimeOffset());
        Assert.Equal(at.AddSeconds(15), activity.GetProperty("lastReceivedAt").GetDateTimeOffset());
        Assert.Equal(at.AddSeconds(5), activity.GetProperty("lastAdvertAt").GetDateTimeOffset());
        var region = Assert.Single(activity.GetProperty("heardIn").EnumerateArray());
        Assert.Equal("TST", region.GetProperty("regionCode").GetString());
        Assert.Equal(at.AddSeconds(15), region.GetProperty("lastReceivedAt").GetDateTimeOffset());
        var neighbor = Assert.Single(activity.GetProperty("neighbors").EnumerateArray());
        Assert.Equal(peerId, neighbor.GetProperty("id").GetGuid());
        Assert.Equal(7, neighbor.GetProperty("observations").GetInt32());
        Assert.Equal(6, neighbor.GetProperty("outgoing").GetInt32());
        Assert.Equal(1, neighbor.GetProperty("incoming").GetInt32());
        var reverse = Assert.Single(
            (await ActivityAsync(peerId)).GetProperty("neighbors").EnumerateArray()
        );
        Assert.Equal(6, reverse.GetProperty("incoming").GetInt32());
        Assert.Equal(JsonValueKind.Null, (await ActivityAsync(Guid.NewGuid())).ValueKind);

        const string history = """
            query ($id: ID!, $after: Cursor) { meshNodeAdvertReceptions(id: $id, first: 5, after: $after) {
                edges { node { id arrivedAt heardAt snr rssi region { code } packet { __typename ... on MeshPacket { pathHops { prefix } } } } }
                pageInfo { endCursor hasNextPage }
            } }
            """;
        var first = await PostGraphqlQueryAsync(http, history, new { id }, token);
        Assert.False(first.TryGetProperty("errors", out _), first.ToString());
        var page = first.GetProperty("data").GetProperty("meshNodeAdvertReceptions");
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(
            receptions.AsEnumerable().Reverse().Take(5),
            page.GetProperty("edges")
                .EnumerateArray()
                .Select(e => e.GetProperty("node").GetProperty("id").GetGuid())
        );
        var after = page.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        var second = await PostGraphqlQueryAsync(http, history, new { id, after }, token);
        var last = second.GetProperty("data").GetProperty("meshNodeAdvertReceptions");
        Assert.False(last.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(
            receptions[0],
            Assert
                .Single(last.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid()
        );
        var mismatched = await PostGraphqlQueryAsync(
            http,
            history,
            new { id = peerId, after },
            token
        );
        Assert.True(mismatched.TryGetProperty("errors", out _));

        using var collision = GenerateWithPrefix(relay.PublicKey[0]);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(collision, at), at, token);
        var remaining = Assert.Single(
            (await ActivityAsync(id)).GetProperty("neighbors").EnumerateArray()
        );
        Assert.Equal(2, remaining.GetProperty("observations").GetInt32());

        async Task<JsonElement> ActivityAsync(Guid nodeId)
        {
            var result = await PostGraphqlQueryAsync(
                http,
                """
                query ($id: ID!) { meshNodeActivity(id: $id) {
                    regionCode firstSeenAt lastReceivedAt lastAdvertAt heardIn { regionCode lastReceivedAt }
                    neighbors { id outgoing incoming observations }
                } }
                """,
                new { id = nodeId },
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty("meshNodeActivity");
        }
    }

    private static WebApplication BuildLiveGateway(
        TestDatabase database,
        StalledSocketSend? stalledSend = null,
        IClock? clock = null,
        string? detail = null
    ) =>
        GatewayApplication.Build(
            new WebApplicationOptions { EnvironmentName = "Development" },
            builder =>
            {
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Gateway:EnableReceptionReads"] = "true",
                        ["Gateway:CursorSigningKey"] = ReceptionGraphQLTests.TestCursorKey,
                        ["ConnectionStrings:pulsas"] = database.ConnectionString,
                        ["Paths:MinimumHopPrefixBytes"] = database.Policy.MinimumBytes.ToString(),
                        ["Retention:Detail"] = detail,
                    }
                );
                if (clock is not null)
                {
                    builder.Services.AddSingleton(clock);
                }
                builder.Services.AddSingleton<ObservedLiveSource>();
                builder.Services.AddSingleton<ILiveSubscriptionSource>(services =>
                    services.GetRequiredService<ObservedLiveSource>()
                );
                if (stalledSend is not null)
                {
                    builder.Services.AddSingleton<IStartupFilter>(stalledSend);
                }
            }
        );

    [PathPgmqTheory]
    [InlineData("receptions", false)]
    [InlineData("replacement", false)]
    [InlineData("receptions", true)]
    [InlineData("replacement", true)]
    public async Task Live_replacement_waits_for_cleanup_without_disconnecting_siblings(
        string replacementId,
        bool cancelPending
    )
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        var source = gateway.Services.GetRequiredService<ObservedLiveSource>();
        const string nodes = "subscription { meshNodeChanged { id } }";
        const string receptions = "subscription { meshPacketReceptionProcessed { id } }";
        await SubscribeLiveAsync(gateway, socket, "registry", nodes, null, token);
        await SubscribeLiveAsync(gateway, socket, "sibling", nodes, null, token);
        await SubscribeLiveAsync(gateway, socket, "receptions", receptions, null, token);
        var cleanup = source.HoldNextReceptionCleanup();
        try
        {
            await SendLiveAsync(socket, new { id = "receptions", type = "complete" }, token);
            await cleanup.Started.Task.WaitAsync(token);
            await SendReplacementAsync();
            await AssertReplacementPendingAsync();
            if (cancelPending)
            {
                await SendLiveAsync(socket, new { id = replacementId, type = "complete" }, token);
                await SendReplacementAsync();
                await AssertReplacementPendingAsync();
            }
        }
        finally
        {
            cleanup.Release.TrySetResult();
        }
        await source.Registrations.Reader.ReadAsync(token);

        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var receptionId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(advertiser, at),
            at,
            token
        );
        // Both node subscriptions receive the reporting identity and the advertised node.
        var results = new HashSet<(string Operation, Guid Id)>();
        for (var index = 0; index < 5; index++)
        {
            var message = await ReadLiveAsync(socket, token);
            Assert.Equal("next", message.GetProperty("type").GetString());
            var operation = message.GetProperty("id").GetString()!;
            var field =
                operation == replacementId ? "meshPacketReceptionProcessed" : "meshNodeChanged";
            var resultId = message
                .GetProperty("payload")
                .GetProperty("data")
                .GetProperty(field)
                .GetProperty("id")
                .GetGuid();
            Assert.True(results.Add((operation, resultId)));
        }
        Assert.Contains((replacementId, receptionId), results);
        foreach (var key in new[] { observer, advertiser })
        {
            var nodeId = await ReadNodeIdAsync(database, key, token);
            Assert.Contains(("registry", nodeId), results);
            Assert.Contains(("sibling", nodeId), results);
        }
        await CloseLiveSocketAsync(socket, token);

        Task SendReplacementAsync() =>
            SendLiveAsync(
                socket,
                new
                {
                    id = replacementId,
                    type = "subscribe",
                    payload = new { query = receptions },
                },
                token
            );

        async Task AssertReplacementPendingAsync()
        {
            // Ping is handled by the same native receive loop, after the replacement request.
            await SendLiveAsync(socket, new { type = "ping" }, token);
            Assert.Equal(
                "pong",
                (await ReadLiveAsync(socket, token)).GetProperty("type").GetString()
            );
            Assert.False(source.Registrations.Reader.TryRead(out _));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Live_native_transport_accepts_only_the_configured_frontend_origin(
        bool enabled
    )
    {
        const string frontendOrigin = "http://127.0.0.1:5173";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var gateway = BuildSocketOriginGateway(enabled ? frontendOrigin : null);
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var http = LiveHttpClient(gateway);
        using var health = await http.GetAsync("/health", token);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var url = LiveSocketUrl(gateway);

        if (enabled)
        {
            using var socket = await OpenLiveSocketAsync(gateway, token, frontendOrigin);
            await CloseLiveSocketAsync(socket, token);
        }
        else
        {
            await AssertRejectedAsync(frontendOrigin, HttpStatusCode.Forbidden);
        }

        await AssertRejectedAsync("http://localhost:5173", HttpStatusCode.Forbidden);
        await AssertRejectedAsync("http://127.0.0.1:5174", HttpStatusCode.Forbidden);
        await AssertRejectedAsync("https://127.0.0.1:5173", HttpStatusCode.Forbidden);
        await AssertRejectedAsync("null", HttpStatusCode.Forbidden);
        await AssertRejectedAsync($"{frontendOrigin}, {frontendOrigin}", HttpStatusCode.Forbidden);
        if (enabled)
        {
            await AssertRejectedAsync(frontendOrigin, HttpStatusCode.BadRequest, "graphql-ws");
        }

        http.DefaultRequestHeaders.Add("Origin", frontendOrigin);
        using var request = new StringContent(
            "{\"query\":\"{ __typename }\"}",
            Encoding.UTF8,
            "application/json"
        );
        using var response = await http.PostAsync("/graphql", request, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var nonUpgrade = await http.GetAsync("/graphql/ws", token);
        Assert.Equal(HttpStatusCode.Forbidden, nonUpgrade.StatusCode);

        async Task AssertRejectedAsync(
            string origin,
            HttpStatusCode status,
            string protocol = "graphql-transport-ws"
        )
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.AddSubProtocol(protocol);
            socket.Options.SetRequestHeader("Origin", origin);
            await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(url, token));
            Assert.Equal(status, socket.HttpStatusCode);
        }
    }

    [Theory]
    [InlineData("http://example.org")]
    [InlineData("http://user@localhost")]
    [InlineData("http://@localhost:5173")]
    [InlineData("http://127.0.0.1:5173/")]
    [InlineData("http://127.0.0.1:5173?x=1")]
    [InlineData("https://127.0.0.1:5173")]
    public void Live_native_transport_rejects_invalid_frontend_origin_configuration(string origin)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            BuildSocketOriginGateway(origin)
        );
        Assert.Contains("Gateway:WebSocketFrontendOrigin", exception.Message);
    }

    private static WebApplication BuildSocketOriginGateway(string? frontendOrigin) =>
        GatewayApplication.Build(new() { EnvironmentName = Environments.Development }, builder =>
        {
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Gateway:EnableReceptionReads"] = "true",
                    ["Gateway:CursorSigningKey"] = ReceptionGraphQLTests.TestCursorKey,
                    ["Gateway:WebSocketFrontendOrigin"] = frontendOrigin,
                    ["ConnectionStrings:pulsas"] = "Host=127.0.0.1;Database=unused",
                }
            );
            // Exercise the real upgrade and origin guards without starting the PostgreSQL listener.
            builder.Host.ConfigureContainer<IServiceCollection>(services =>
            {
                var listener = services.Single(service =>
                    service.ServiceType == typeof(IHostedService)
                    && service.ImplementationFactory?.Method.ReturnType
                        == typeof(PostgresSubscriptionListener)
                );
                services.Remove(listener);
            });
        });

    [PgmqFact]
    public async Task Live_native_transport_restricts_upgrades_and_releases_operations_on_listener_loss()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        var url = LiveSocketUrl(gateway);
        using (var foreign = new ClientWebSocket())
        {
            foreign.Options.CollectHttpResponseDetails = true;
            foreign.Options.AddSubProtocol("graphql-transport-ws");
            foreign.Options.SetRequestHeader("Origin", "http://foreign.invalid");
            await Assert.ThrowsAsync<WebSocketException>(() => foreign.ConnectAsync(url, token));
            Assert.Equal(HttpStatusCode.Forbidden, foreign.HttpStatusCode);
        }
        using (var wrongProtocol = new ClientWebSocket())
        {
            wrongProtocol.Options.CollectHttpResponseDetails = true;
            wrongProtocol.Options.AddSubProtocol("graphql-ws");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                wrongProtocol.ConnectAsync(url, token)
            );
            Assert.Equal(HttpStatusCode.BadRequest, wrongProtocol.HttpStatusCode);
        }
        using (var foreignHost = new ClientWebSocket())
        {
            foreignHost.Options.CollectHttpResponseDetails = true;
            foreignHost.Options.AddSubProtocol("graphql-transport-ws");
            foreignHost.Options.SetRequestHeader("Host", "foreign.invalid");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                foreignHost.ConnectAsync(url, token)
            );
            Assert.Equal(HttpStatusCode.NotFound, foreignHost.HttpStatusCode);
        }
        using (var http = LiveHttpClient(gateway))
        {
            Assert.Equal(
                HttpStatusCode.MethodNotAllowed,
                (await http.GetAsync("/graphql", token)).StatusCode
            );
            var rejected = await PostGraphqlQueryAsync(
                http,
                "subscription { meshNodeChanged { id } }",
                new { },
                token
            );
            Assert.True(rejected.TryGetProperty("errors", out _), rejected.ToString());
        }
        const string nodes = "subscription { meshNodeChanged { id } }";
        using (var socket = await OpenLiveSocketAsync(gateway, token))
        {
            await SendLiveAsync(
                socket,
                new
                {
                    id = "query",
                    type = "subscribe",
                    payload = new { query = "{ __typename }" },
                },
                token
            );
            var rejected = await ReadLiveAsync(socket, token);
            Assert.Equal("error", rejected.GetProperty("type").GetString());

            foreach (var id in new[] { "1", "2", "3" })
            {
                await SubscribeLiveAsync(gateway, socket, id, nodes, null, token);
            }
            await SendLiveAsync(socket, new { id = "1", type = "complete" }, token);
            await gateway
                .Services.GetRequiredService<ObservedLiveSource>()
                .Disposals.Reader.ReadAsync(token);
            await SubscribeLiveAsync(gateway, socket, "replacement", nodes, null, token);
            await using var db = new NpgsqlConnection(database.ConnectionString);
            await db.OpenAsync(token);
            await using var terminate = new NpgsqlCommand(
                """
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                WHERE datname = current_database() AND application_name = 'pulsas-v1-live-listener'
                """,
                db
            );
            Assert.Equal(true, await terminate.ExecuteScalarAsync(token));
            var ended = new HashSet<string?>();
            while (ended.Count < 3)
            {
                var message = await ReadLiveAsync(socket, token);
                Assert.Equal("complete", message.GetProperty("type").GetString());
                Assert.True(ended.Add(message.GetProperty("id").GetString()));
            }
            Assert.True(ended.SetEquals(["2", "3", "replacement"]));
            await gateway
                .Services.GetRequiredService<PostgresSubscriptionListener>()
                .Listening.WaitAsync(token);
            await SubscribeLiveAsync(gateway, socket, "resumed", nodes, null, token);
            await CloseLiveSocketAsync(socket, token);
        }
        using (var socket = await OpenLiveSocketAsync(gateway, token))
        {
            var disposals = gateway
                .Services.GetRequiredService<ObservedLiveSource>()
                .Disposals.Reader;
            while (disposals.TryRead(out _)) { }
            foreach (var id in new[] { "1", "2", "3" })
            {
                await SubscribeLiveAsync(gateway, socket, id, nodes, null, token);
            }
            await SendLiveAsync(
                socket,
                new
                {
                    id = "4",
                    type = "subscribe",
                    payload = new { query = nodes },
                },
                token
            );
            // Deliberately leave the client unread while admission closes the connection.
            for (var index = 0; index < 3; index++)
            {
                await disposals.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(2), token);
            }
        }
        using (var socket = await OpenLiveSocketAsync(gateway, token))
        {
            var part = new ArraySegment<byte>(new byte[9000]);
            await socket.SendAsync(part, WebSocketMessageType.Text, false, token);
            await socket.SendAsync(part, WebSocketMessageType.Text, true, token);
            var closed = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), token);
            Assert.Equal(WebSocketMessageType.Close, closed.MessageType);
            Assert.Equal(WebSocketCloseStatus.MessageTooBig, closed.CloseStatus);
        }
    }

    [PgmqFact]
    public async Task Live_chat_publishes_once_per_message_to_the_correct_public_channel()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var channels = PacketConfiguration
            .Read(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["chat:hashtags:0"] = "#live-test",
                            ["chat:hashtags:1"] = "#live-other",
                        }
                    )
                    .Build()
            )
            .Channels;
        var channel = channels.Single(value => value.Name == "#live-test");
        var other = channels.Single(value => value.Name == "#live-other");
        var channelId = Guid.CreateVersion7();
        var otherId = Guid.CreateVersion7();
        await using (var setup = database.CreateDbContext())
        {
            setup.Channels.AddRange(
                new Channel
                {
                    Id = channelId,
                    Name = channel.Name,
                    Kind = ChannelKind.Hashtag,
                    Active = true,
                    Public = true,
                },
                new Channel
                {
                    Id = otherId,
                    Name = other.Name,
                    Kind = ChannelKind.Hashtag,
                    Active = true,
                    Public = true,
                }
            );
            await setup.SaveChangesAsync(token);
        }
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        const string operation = """
            subscription ($channelId: ID!) { meshChannelMessageAdded(channelId: $channelId) { id text } }
            """;
        await SubscribeLiveAsync(gateway, socket, "chat", operation, new { channelId }, token);
        await SubscribeLiveAsync(
            gateway,
            socket,
            "other",
            operation,
            new { channelId = otherId },
            token
        );
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        using var selectedKey = channel.CreateKey();
        var text = EncodeMessage("first message", selectedKey);
        await DeliverAsync(text, [], at);
        var first = (await NextLiveAsync(socket, "chat", token)).GetProperty(
            "meshChannelMessageAdded"
        );
        Assert.Equal("first message", first.GetProperty("text").GetString());
        await DeliverAsync(text, [0x11], at.AddSeconds(1));
        await using (var db = database.CreateDbContext())
        {
            Assert.Equal(1, await db.ChatMessages.CountAsync(token));
            Assert.Equal(2, await db.ReceptionPathAssessments.CountAsync(token));
        }
        using var otherKey = other.CreateKey();
        await DeliverAsync(EncodeMessage("other message", otherKey), [], at.AddSeconds(2));
        var otherMessage = (await NextLiveAsync(socket, "other", token)).GetProperty(
            "meshChannelMessageAdded"
        );
        Assert.Equal("other message", otherMessage.GetProperty("text").GetString());

        await using (var db = database.CreateDbContext())
        {
            await db
                .Channels.Where(row => row.Id == otherId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.Active, false),
                    token
                );
            await db
                .Channels.Where(row => row.Id == channelId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.Public, false),
                    token
                );
        }
        // Even hints that became stale after commit cannot disclose no-longer-visible content.
        await using (var db = database.CreateDbContext())
        {
            var receptionId = await db.MeshPacketReceptions.Select(row => row.Id).FirstAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            await LiveNotifications.PublishAsync(
                db,
                receptionId,
                LiveNotifications.ChannelMessageAdded,
                $"{channelId:D}:{first.GetProperty("id").GetGuid():D}",
                token
            );
            await LiveNotifications.PublishAsync(
                db,
                receptionId,
                LiveNotifications.ChannelMessageAdded,
                $"{otherId:D}:{otherMessage.GetProperty("id").GetGuid():D}",
                token
            );
            await transaction.CommitAsync(token);
        }
        var pending = NextLiveAsync(socket, "chat", token);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            pending.WaitAsync(TimeSpan.FromMilliseconds(150), token)
        );
        await using (var db = database.CreateDbContext())
        {
            await db
                .Channels.Where(row => row.Id == channelId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Public, true), token);
        }
        await DeliverAsync(EncodeMessage("next public message", selectedKey), [], at.AddSeconds(3));
        Assert.Equal(
            "next public message",
            (await pending).GetProperty("meshChannelMessageAdded").GetProperty("text").GetString()
        );
        await CloseLiveSocketAsync(socket, token);

        static byte[] EncodeMessage(string message, GroupChannelKey key) =>
            GroupTextCodec
                .Encode(new(100, message, 0), key)
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: bytes => bytes
                );

        async Task DeliverAsync(byte[] payload, byte[] path, DateTimeOffset instant)
        {
            var raw = PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, path: path)
            );
            await ReceiveAsync(database, observer, raw, Guid.CreateVersion7(), instant, token);
            await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
            await using var db = database.CreateDbContext();
            var chat = new GroupTextManager(db, channels, SystemClock.Instance);
            Assert.True(
                await CreateProcessor(database, db, chat: chat)
                    .ProcessNextAsync(database.Options.ContentQueue, token)
            );
        }
    }

    [PgmqFact]
    public async Task Live_chat_upserts_a_distinct_hearing_that_races_first_association()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        const string name = "#upsert";
        using var configuration =
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?> { ["chat:hashtags:0"] = name }
                )
                .Build() as ConfigurationRoot;
        var channels = PacketConfiguration.Read(configuration!).Channels;
        var channelId = Guid.CreateVersion7();
        await using (var setup = database.CreateDbContext())
        {
            setup.Channels.Add(
                new Channel
                {
                    Id = channelId,
                    Name = name,
                    Kind = ChannelKind.Hashtag,
                    Active = true,
                    Public = true,
                }
            );
            await setup.SaveChangesAsync(token);
        }
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        await SubscribeLiveAsync(
            gateway,
            socket,
            "chat",
            """
            subscription ($channelId: ID!) {
              meshChannelMessageUpserted(channelId: $channelId) { id receptionCount lastArrivedAt }
            }
            """,
            new { channelId },
            token
        );

        using var key = GroupChannelKey.FromHashtag(name);
        using var firstObserver = AdvertSigningKey.Generate();
        using var nextObserver = AdvertSigningKey.Generate();
        using var thirdObserver = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var raw = Encode("same encoded message");
        await ReceiveAsync(database, firstObserver, raw, Guid.CreateVersion7(), at, token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);

        var association = new ChatNotificationBarrier();
        var laterIngress = new ChatIngressLockBarrier();
        await using var creator = database.CreateDbContext(association);
        await using var ingest = database.CreateDbContext(laterIngress);
        var create = CreateProcessor(
                database,
                creator,
                chat: new GroupTextManager(creator, channels, SystemClock.Instance)
            )
            .ProcessNextAsync(database.Options.ContentQueue, token);
        await association.Reached.Task.WaitAsync(token);
        await ReceiveAsync(database, nextObserver, raw, Guid.CreateVersion7(), at, token);
        var capture = CreateProcessor(database, ingest)
            .ProcessNextAsync(database.Options.IngestionQueue, token);
        await laterIngress.Attempted.Task.WaitAsync(token);
        association.Release.TrySetResult();
        Assert.True(await create);
        await laterIngress.Acquired.Task.WaitAsync(token);
        var first = await ReadUpsert();
        Assert.Equal(1, first.GetProperty("receptionCount").GetInt64());
        laterIngress.Release.TrySetResult();
        Assert.True(await capture);

        var second = await ReadUpsert();
        Assert.Equal(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        Assert.Equal(2, second.GetProperty("receptionCount").GetInt64());
        Assert.Equal(
            first.GetProperty("lastArrivedAt").GetString(),
            second.GetProperty("lastArrivedAt").GetString()
        );

        await ReceiveAsync(database, nextObserver, raw, Guid.CreateVersion7(), at, token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
        await ReceiveAsync(database, thirdObserver, raw, Guid.CreateVersion7(), at, token);
        var pending = ReadUpsert();
        await using (var reject = database.CreateDbContext(new RejectNotification()))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateProcessor(database, reject)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        var reads = new MeshChannelReadManager(database);
        Assert.Equal(
            2,
            Assert
                .Single(
                    await reads.ReadPublicMessagesByIdAsync(
                        [first.GetProperty("id").GetGuid()],
                        token
                    )
                )
                .ReceptionCount
        );
        await Assert.ThrowsAsync<TimeoutException>(() =>
            pending.WaitAsync(TimeSpan.FromMilliseconds(150), token)
        );
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
        Assert.Equal(3, (await pending).GetProperty("receptionCount").GetInt64());
        await CloseLiveSocketAsync(socket, token);

        byte[] Encode(string text) =>
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.GroupText,
                    GroupTextCodec
                        .Encode(new(100, text), key)
                        .Match(
                            left: error => throw new InvalidOperationException(error.ToString()),
                            right: bytes => bytes
                        )
                )
            );
        async Task<JsonElement> ReadUpsert() =>
            (await NextLiveAsync(socket, "chat", token)).GetProperty("meshChannelMessageUpserted");
    }

    private class ChatNotificationBarrier : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.Contains("pg_notify", StringComparison.Ordinal)
                && Reached.TrySetResult()
            )
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private class ChatIngressLockBarrier : DbCommandInterceptor
    {
        public TaskCompletionSource Attempted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Acquired { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                Attempted.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                Acquired.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private static async Task StartLiveGatewayAsync(WebApplication gateway, CancellationToken token)
    {
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        await gateway
            .Services.GetRequiredService<PostgresSubscriptionListener>()
            .Listening.WaitAsync(token);
    }

    [PgmqFact]
    public async Task Live_listener_overflow_ends_only_the_lagging_stream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = "pulsas-v1-live-listener",
        };
        using var listener = new PostgresSubscriptionListener(
            connection.ConnectionString,
            NullLogger<PostgresSubscriptionListener>.Instance
        );
        await listener.StartAsync(token);
        await listener.Listening.WaitAsync(token);
        await using var slow = listener.ReadChangedNodesAsync(token).GetAsyncEnumerator(token);
        await using var fast = listener.ReadChangedNodesAsync(token).GetAsyncEnumerator(token);
        await using var sender = new NpgsqlConnection(database.ConnectionString);
        await sender.OpenAsync(token);
        var initial = slow.MoveNextAsync().AsTask();
        for (var index = 0; index < 34; index++)
        {
            var next = fast.MoveNextAsync().AsTask();
            var id = Guid.NewGuid();
            await using var notify = new NpgsqlCommand("SELECT pg_notify($1, $2)", sender);
            notify.Parameters.AddWithValue(LiveNotifications.NodeChanged);
            notify.Parameters.AddWithValue(id.ToString("D"));
            await notify.ExecuteNonQueryAsync(token);
            Assert.True(await next);
            Assert.Equal(id, fast.Current);
            if (index == 0)
            {
                Assert.True(await initial);
                Assert.Equal(id, slow.Current);
            }
        }
        Assert.False(await slow.MoveNextAsync());
        await listener.StopAsync(token);
    }

    private static HttpClient LiveHttpClient(WebApplication gateway) =>
        new(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };

    private static Uri LiveSocketUrl(WebApplication gateway) =>
        new UriBuilder(gateway.Urls.Single()) { Scheme = "ws", Path = "/graphql/ws" }.Uri;

    private static async Task<ClientWebSocket> OpenLiveSocketAsync(
        WebApplication gateway,
        CancellationToken token,
        string? origin = null
    )
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol("graphql-transport-ws");
            socket.Options.SetRequestHeader("Origin", origin ?? gateway.Urls.Single());
            await socket.ConnectAsync(LiveSocketUrl(gateway), token);
            await SendLiveAsync(socket, new { type = "connection_init" }, token);
            Assert.Equal(
                "connection_ack",
                (await ReadLiveAsync(socket, token)).GetProperty("type").GetString()
            );
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task SubscribeLiveAsync(
        WebApplication gateway,
        ClientWebSocket socket,
        string id,
        string query,
        object? variables,
        CancellationToken token
    )
    {
        var registration = gateway.Services.GetRequiredService<ObservedLiveSource>().Registrations;
        await SendLiveAsync(
            socket,
            new
            {
                id,
                type = "subscribe",
                payload = new { query, variables },
            },
            token
        );
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await registration.Reader.ReadAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            using var receiveDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            receiveDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            var failure = await ReadLiveAsync(socket, receiveDeadline.Token);
            Assert.Fail($"Subscription '{id}' did not register: {failure}");
        }
    }

    private static Task SendLiveAsync(
        ClientWebSocket socket,
        object message,
        CancellationToken token
    ) =>
        socket.SendAsync(
            new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)),
            WebSocketMessageType.Text,
            true,
            token
        );

    private static async Task<JsonElement> ReadLiveAsync(
        ClientWebSocket socket,
        CancellationToken token
    )
    {
        while (true)
        {
            var buffer = new byte[16384];
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            Assert.True(result.EndOfMessage);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
            if (json.RootElement.GetProperty("type").GetString() != "ping")
            {
                return json.RootElement.Clone();
            }
            await SendLiveAsync(socket, new { type = "pong" }, token);
        }
    }

    private static async Task<JsonElement> NextLiveAsync(
        ClientWebSocket socket,
        string id,
        CancellationToken token
    )
    {
        var message = await ReadLiveAsync(socket, token);
        Assert.True(message.GetProperty("type").GetString() == "next", message.ToString());
        Assert.Equal(id, message.GetProperty("id").GetString());
        var payload = message.GetProperty("payload");
        Assert.False(payload.TryGetProperty("errors", out _), payload.ToString());
        return payload.GetProperty("data");
    }

    private static Task CloseLiveSocketAsync(ClientWebSocket socket, CancellationToken token) =>
        socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);

    private static async Task ProcessLiveWorkAsync(
        TestDatabase database,
        string queue,
        CancellationToken token
    )
    {
        await using var worker = database.CreateDbContext();
        Assert.True(await CreateProcessor(database, worker).ProcessNextAsync(queue, token));
    }

    private class RejectNotification : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("pg_notify", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Synthetic notification command failure.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [PgmqFact]
    public async Task Live_native_transport_aborts_a_stalled_send_and_disposes_subscriptions()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var stalledSend = new StalledSocketSend();
        await using var gateway = BuildLiveGateway(database, stalledSend);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        const string operation = "subscription { meshNodeChanged { id } }";
        await SubscribeLiveAsync(gateway, socket, "nodes", operation, null, token);
        await SubscribeLiveAsync(gateway, socket, "sibling", operation, null, token);
        stalledSend.Stall();
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(advertiser, at), at, token);
        await stalledSend.Started.Task.WaitAsync(token);
        await stalledSend.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(6), token);
        var disposals = gateway.Services.GetRequiredService<ObservedLiveSource>().Disposals.Reader;
        await disposals.ReadAsync(token);
        await disposals.ReadAsync(token);
    }

    // Install below the Gateway's deadline wrapper. This substitutes only the blocked write,
    // avoiding a dependence on OS socket buffer sizes; receive/abort still use the real socket.
    private class StalledSocketSend : IStartupFilter
    {
        private int stall;
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Aborted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Stall() => Volatile.Write(ref stall, 1);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.UseWebSockets();
                app.Use(
                    async (context, invoke) =>
                    {
                        if (context.Features.Get<IHttpWebSocketFeature>() is { } feature)
                        {
                            context.Features.Set<IHttpWebSocketFeature>(
                                new StallingFeature(feature, this)
                            );
                        }
                        await invoke(context);
                    }
                );
                next(app);
            };

        private class StallingFeature(IHttpWebSocketFeature feature, StalledSocketSend owner)
            : IHttpWebSocketFeature
        {
            public bool IsWebSocketRequest => feature.IsWebSocketRequest;

            public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) =>
                new StallingSocket(await feature.AcceptAsync(context), owner);
        }

        private class StallingSocket(WebSocket socket, StalledSocketSend owner) : WebSocket
        {
            public override WebSocketCloseStatus? CloseStatus => socket.CloseStatus;
            public override string? CloseStatusDescription => socket.CloseStatusDescription;
            public override WebSocketState State => socket.State;
            public override string? SubProtocol => socket.SubProtocol;

            public override void Abort()
            {
                socket.Abort();
                owner.Aborted.TrySetResult();
            }

            public override void Dispose() => socket.Dispose();

            public override Task CloseAsync(
                WebSocketCloseStatus status,
                string? description,
                CancellationToken token
            ) => socket.CloseAsync(status, description, token);

            public override Task CloseOutputAsync(
                WebSocketCloseStatus status,
                string? description,
                CancellationToken token
            ) => socket.CloseOutputAsync(status, description, token);

            public override Task<WebSocketReceiveResult> ReceiveAsync(
                ArraySegment<byte> buffer,
                CancellationToken token
            ) => socket.ReceiveAsync(buffer, token);

            public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(
                Memory<byte> buffer,
                CancellationToken token
            ) => socket.ReceiveAsync(buffer, token);

            public override Task SendAsync(
                ArraySegment<byte> buffer,
                WebSocketMessageType type,
                bool end,
                CancellationToken token
            ) => SendAsync(buffer.AsMemory(), type, end, token).AsTask();

            public override ValueTask SendAsync(
                ReadOnlyMemory<byte> buffer,
                WebSocketMessageType type,
                bool end,
                CancellationToken token
            )
            {
                if (Volatile.Read(ref owner.stall) == 0)
                {
                    return socket.SendAsync(buffer, type, end, token);
                }
                owner.Started.TrySetResult();
                return new ValueTask(owner.Aborted.Task);
            }
        }
    }

    private class ObservedLiveSource(PostgresSubscriptionListener inner) : ILiveSubscriptionSource
    {
        private CleanupGate? receptionCleanup;

        public CleanupGate HoldNextReceptionCleanup()
        {
            var gate = new CleanupGate();
            Volatile.Write(ref receptionCleanup, gate);
            return gate;
        }

        public class CleanupGate
        {
            public TaskCompletionSource Started { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public System.Threading.Channels.Channel<bool> Registrations { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<bool>();
        public System.Threading.Channels.Channel<bool> Disposals { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<bool>();

        public IAsyncEnumerable<Guid> ReadProcessedReceptionsAsync(
            CancellationToken cancellationToken
        ) =>
            ObserveAsync(
                inner.ReadProcessedReceptionsAsync(cancellationToken),
                cancellationToken,
                holdReceptionCleanup: true
            );

        public IAsyncEnumerable<Guid> ReadAddedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) =>
            ObserveAsync(
                inner.ReadAddedMessagesAsync(channelId, cancellationToken),
                cancellationToken
            );

        public IAsyncEnumerable<Guid> ReadUpsertedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) =>
            ObserveAsync(
                inner.ReadUpsertedMessagesAsync(channelId, cancellationToken),
                cancellationToken
            );

        public IAsyncEnumerable<Guid> ReadChangedNodesAsync(CancellationToken cancellationToken) =>
            ObserveAsync(inner.ReadChangedNodesAsync(cancellationToken), cancellationToken);

        public IAsyncEnumerable<Guid> ReadChangedObserversAsync(
            CancellationToken cancellationToken
        ) => ObserveAsync(inner.ReadChangedObserversAsync(cancellationToken), cancellationToken);

        private async IAsyncEnumerable<Guid> ObserveAsync(
            IAsyncEnumerable<Guid> stream,
            [EnumeratorCancellation] CancellationToken cancellationToken,
            bool holdReceptionCleanup = false
        )
        {
            try
            {
                await using var iterator = stream.GetAsyncEnumerator(cancellationToken);
                var next = iterator.MoveNextAsync();
                if (!next.IsCompleted)
                {
                    Registrations.Writer.TryWrite(true);
                }
                while (await next)
                {
                    yield return iterator.Current;
                    next = iterator.MoveNextAsync();
                }
            }
            finally
            {
                if (
                    holdReceptionCleanup
                    && Interlocked.Exchange(ref receptionCleanup, null) is { } gate
                )
                {
                    gate.Started.TrySetResult();
                    await gate.Release.Task;
                }
                Disposals.Writer.TryWrite(true);
            }
        }
    }
}
