using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.GraphQL;
using Pulsas.TrafficGenerator;
using Pulsas.TrafficGenerator.Simulation;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [Fact]
    public void Online_expires_at_exactly_one_minute_without_a_report()
    {
        var now = SystemClock.Instance.GetCurrentInstant();
        var at = now - Duration.FromMinutes(1);
        var row = new ObserverRow(Guid.NewGuid(), new byte[32], null, at, at, at, at, "TST");
        var fresh = new Observer(row, now - Duration.FromMilliseconds(1));
        Assert.True(fresh.Online);
        Assert.Equal(59, fresh.UptimeSeconds);
        var stale = new Observer(row, now);
        Assert.Equal(MeshObserverStatus.Stale, stale.Status);
        Assert.False(stale.Online);
        Assert.Null(stale.UptimeSeconds);
    }

    [PgmqFact]
    public async Task Stale_worker_reloads_the_winning_status_before_archiving_its_report()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var receiver = new ReportReceiver(database, Options.Create(database.Options));
        var identity = new ObserverIdentity(new string('a', 64), "Reporter");
        var now = DateTimeOffset.UtcNow;
        async Task Deliver(ReportQueueProcessor processor, string state, int offset)
        {
            await receiver.ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. ObserverReports.Status(identity, state, now.AddSeconds(offset))],
                    $"meshcore/TST/{identity.PublicKey}/status",
                    "ws://synthetic.invalid/mqtt",
                    now
                ),
                token
            );
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        }

        await using var first = database.CreateDbContext();
        await Deliver(CreateProcessor(database, first), "online", -30);
        await using var slow = database.CreateDbContext();
        var initial = await slow.Observers.SingleAsync(token);
        await using var fast = database.CreateDbContext();
        await Deliver(CreateProcessor(database, fast), "offline", 0);
        await Deliver(CreateProcessor(database, slow), "online", -10);
        var winner = await slow.Observers.AsNoTracking().SingleAsync(token);
        Assert.Null(winner.OnlineSince);
        Assert.Equal(
            now.ToUnixTimeMilliseconds(),
            winner.LastStatusAt!.Value.ToUnixTimeMilliseconds()
        );
        Assert.Equal(initial.ModifiedAt, winner.ModifiedAt);
        Assert.False(await slow.MeshPacketReceptions.AnyAsync(token));
        var node = await slow.MeshNodes.SingleAsync(token);
        Assert.Equal(winner.PublicKey, node.PublicKey);
        Assert.Null(node.Name);
        Assert.Null(node.AdvertMetadataTimestamp);
        Assert.Equal(identity.SyntheticUptimeSeconds(now), winner.DeviceUptimeSeconds);
    }

    [PgmqFact]
    public async Task Observer_presence_is_independent_of_receptions_and_statistics_are_batched()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var key = AdvertSigningKey.Generate();
        using var silent = AdvertSigningKey.Generate();
        var id = Convert.ToHexStringLower(key.PublicKey.AsSpan());
        var packetOnly = Convert.ToHexStringLower(silent.PublicKey.AsSpan());
        var statusOnly = new string('b', 64);
        var now = DateTimeOffset.UtcNow.AddSeconds(-1);
        var raw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1])
        );
        await ReceiveAndProcessAsync(database, key, raw, now.AddHours(-2), token);
        await ReceiveAndProcessAsync(database, key, raw, now.AddMinutes(-2), token);
        await ReceiveAndProcessAsync(database, silent, raw, now, token);
        var receiver = new ReportReceiver(database, Options.Create(database.Options));
        async Task Report(string observer, string state, int seconds, string? claim = null)
        {
            var bytes = ObserverReports.Status(
                new(claim ?? observer, "Reporter"),
                state,
                now.AddSeconds(seconds)
            );
            await receiver.ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. bytes],
                    $"meshcore/TST/{observer}/status",
                    "ws://synthetic.invalid/mqtt",
                    now
                ),
                token
            );
            await using var db = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        await Report(statusOnly, "online", -120);
        await Report(id, "online", -100);
        await Report(id, "online", -40); // Exactly a minute apart starts a new streak.
        await Report(id, "online", -10);
        await Report(id, "offline", -10);
        await Report(id, "offline", -20);
        await Report(packetOnly, "online", -1, id);
        await Report(packetOnly, "online", 600);
        await Report(packetOnly, "invalid", -1);

        var reads = new TrafficReadInterceptor();
        await using var gateway = BuildTrafficGateway(database, reads);
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        async Task<JsonElement> Query(bool? online = null)
        {
            var response = await PostGraphqlQueryAsync(
                client,
                """
                query NodeObservers($online: Boolean, $includeStats: Boolean!) {
                  observers(first: 100, filter: { online: $online }) {
                    edges { node {
                      id publicKey name regionCode status online lastStatusAt lastOnlineAt uptimeSeconds
                      packetStats @include(if: $includeStats) { packetsLastHour totalPackets lastPacketAt lastRegionCode }
                    } }
                    pageInfo { hasNextPage endCursor }
                  }
                }
                """,
                new { online, includeStats = online is null },
                token
            );
            Assert.False(response.TryGetProperty("errors", out _), response.ToString());
            return response.GetProperty("data").GetProperty("observers");
        }
        var all = await Query();
        Assert.Equal(2, reads.Count);
        var active = ObserverNode(all, id);
        Assert.Equal("ONLINE", active.GetProperty("status").GetString());
        Assert.True(active.GetProperty("online").GetBoolean());
        Assert.Equal("TST", active.GetProperty("regionCode").GetString());
        Assert.InRange(active.GetProperty("uptimeSeconds").GetInt64(), 40, 99);
        var counts = active.GetProperty("packetStats");
        Assert.Equal(1, counts.GetProperty("packetsLastHour").GetInt64());
        Assert.Equal(2, counts.GetProperty("totalPackets").GetInt64());
        Assert.Equal("TST", counts.GetProperty("lastRegionCode").GetString());
        Assert.Equal(
            now.AddMinutes(-2).ToUnixTimeMilliseconds(),
            counts.GetProperty("lastPacketAt").GetDateTimeOffset().ToUnixTimeMilliseconds()
        );
        var stale = ObserverNode(all, statusOnly);
        Assert.Equal("STALE", stale.GetProperty("status").GetString());
        Assert.Equal(0, stale.GetProperty("packetStats").GetProperty("totalPackets").GetInt64());
        Assert.Equal(
            JsonValueKind.Null,
            stale.GetProperty("packetStats").GetProperty("lastPacketAt").ValueKind
        );
        Assert.Equal("UNKNOWN", ObserverNode(all, packetOnly).GetProperty("status").GetString());
        Assert.Single((await Query(true)).GetProperty("edges").EnumerateArray());
        Assert.Equal(3, reads.Count);
        await Report(id, "offline", -5);
        var inactive = await Query(false);
        Assert.Equal(3, inactive.GetProperty("edges").GetArrayLength());
        var offline = ObserverNode(inactive, id);
        Assert.Equal("OFFLINE", offline.GetProperty("status").GetString());
        Assert.False(offline.GetProperty("online").GetBoolean());
        Assert.Equal(JsonValueKind.Null, offline.GetProperty("uptimeSeconds").ValueKind);
        Assert.Equal(
            active.GetProperty("lastOnlineAt").GetString(),
            offline.GetProperty("lastOnlineAt").GetString()
        );
        await Report(id, "online", 0);
        await using var stored = database.CreateDbContext();
        var resumed = await stored.Observers.SingleAsync(
            row => row.PublicKey == key.PublicKey.ToArray(),
            token
        );
        Assert.Equal(resumed.LastStatusAt, resumed.OnlineSince);
        Assert.NotNull(resumed.OnlineSince);
        var mqttId = await ReadNodeIdAsync(database, key, token);
        var overview = await PostGraphqlQueryAsync(
            client,
            """
            query ($node: ID!, $observer: ID!) {
              meshNodeById(id: $node) {
                hasAcceptedAdvert observer { id deviceUptimeSeconds packetStats { totalPackets } }
              }
              meshPacketReceptions(first: 3, filter: { observerIds: [$observer] }) {
                edges { node { id observer { id } packet { ... on MeshPacket { payload { type } } } } }
              }
            }
            """,
            new { node = mqttId, observer = resumed.Id },
            token
        );
        Assert.False(overview.TryGetProperty("errors", out _), overview.ToString());
        var data = overview.GetProperty("data");
        var mqtt = data.GetProperty("meshNodeById");
        Assert.False(mqtt.GetProperty("hasAcceptedAdvert").GetBoolean());
        Assert.Equal(
            resumed.DeviceUptimeSeconds,
            mqtt.GetProperty("observer").GetProperty("deviceUptimeSeconds").GetInt64()
        );
        var received = data.GetProperty("meshPacketReceptions").GetProperty("edges");
        Assert.Equal(2, received.GetArrayLength());
        Assert.All(received.EnumerateArray(), edge =>
            Assert.Equal(
                resumed.Id,
                edge.GetProperty("node").GetProperty("observer").GetProperty("id").GetGuid()
            )
        );
    }

    [PgmqFact]
    public async Task Registry_tracks_new_observers_by_full_key_and_loads_reported_device_details()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var run = new NetworkScenario(new());
        var device = run.Observers.First(o => o.Model == "RAK4631");
        using var listener = AdvertSigningKey.Generate();
        var now = DateTimeOffset.UtcNow;
        var key = Convert.FromHexString(device.PublicKey).ToImmutableArray();
        var station = NearKeyNode(key, 32, "Station");
        var other = NearKeyNode(key, 31, "Near");
        var packetOnly = NearKeyNode(listener.PublicKey, 32, "Listener");
        await using (var seed = database.CreateDbContext())
        {
            seed.MeshNodes.AddRange(station, packetOnly, other);
            await seed.SaveChangesAsync(token);
        }
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        await SubscribeLiveAsync(
            gateway,
            socket,
            "nodes",
            "subscription { meshNodeChanged { id actsAsObserver } }",
            null,
            token
        );

        async Task Deliver(byte[] payload)
        {
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. payload],
                    $"meshcore/TST/{device.PublicKey}/status",
                    "ws://synthetic.invalid/mqtt",
                    now
                ),
                token
            );
            await using var db = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        async Task ExpectObserver(Guid nodeId)
        {
            var change = (await NextLiveAsync(socket, "nodes", token)).GetProperty(
                "meshNodeChanged"
            );
            Assert.Equal(nodeId, change.GetProperty("id").GetGuid());
            Assert.True(change.GetProperty("actsAsObserver").GetBoolean());
        }
        await Deliver(ObserverReports.Status(device, "online", now.AddSeconds(-5)));
        await ExpectObserver(station.Id);
        async Task Sample(int offset, object? nested, long? fallback, long expected)
        {
            await Deliver(
                JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        origin_id = device.PublicKey,
                        status = "online",
                        timestamp = now.AddSeconds(offset),
                        stats = new { uptime_secs = nested },
                        uptime_secs = fallback,
                    }
                )
            );
            await using var check = database.CreateDbContext();
            Assert.Equal(expected, (await check.Observers.SingleAsync(token)).DeviceUptimeSeconds);
        }
        await Sample(-4, 600, 42, 600);
        await Sample(-4, 12, null, 600);
        await Sample(-3, null, 45, 45);
        await Sample(-2, 1.5, null, 45);
        await Sample(-1, 0, null, 0);
        await Deliver(
            ObserverReports.Status(
                device with
                {
                    Model = "old",
                    Firmware = "old",
                    ClientVersion = "old",
                },
                "online",
                now.AddSeconds(-6)
            )
        );
        await Deliver(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = device.PublicKey,
                    status = "offline",
                    timestamp = now,
                    model = " ",
                    client_version = 3,
                    stats = new { uptime_secs = -1 },
                }
            )
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1])),
            now,
            token
        );
        await ExpectObserver(packetOnly.Id);
        await CloseLiveSocketAsync(socket, token);

        await using var stored = database.CreateDbContext();
        var row = await stored.Observers.SingleAsync(o => o.PublicKey == station.PublicKey, token);
        Assert.Equal("meshcore-dev/meshcore-ha:3.0.7", row.ClientVersion);
        using var http = LiveHttpClient(gateway);
        var response = await PostGraphqlQueryAsync(
            http,
            """
            { meshNodes(first: 10) { edges { node {
                publicKey actsAsObserver observer { status firmwareVersion hardwareModel clientVersion deviceUptimeSeconds }
            } } } }
            """,
            new { },
            token
        );
        Assert.False(response.TryGetProperty("errors", out _), response.ToString());
        var nodes = response.GetProperty("data").GetProperty("meshNodes");
        var match = ObserverNode(nodes, device.PublicKey);
        Assert.True(match.GetProperty("actsAsObserver").GetBoolean());
        var details = match.GetProperty("observer");
        Assert.Equal("OFFLINE", details.GetProperty("status").GetString());
        Assert.Equal(0, details.GetProperty("deviceUptimeSeconds").GetInt64());
        Assert.Equal("RAK4631", details.GetProperty("hardwareModel").GetString());
        Assert.Equal("v1.17.0", details.GetProperty("firmwareVersion").GetString());
        Assert.Equal(
            "meshcore-dev/meshcore-ha:3.0.7",
            details.GetProperty("clientVersion").GetString()
        );
        var unknown = ObserverNode(nodes, Convert.ToHexStringLower(packetOnly.PublicKey));
        Assert.Equal(
            JsonValueKind.Null,
            unknown.GetProperty("observer").GetProperty("deviceUptimeSeconds").ValueKind
        );
        Assert.Equal(
            JsonValueKind.Null,
            unknown.GetProperty("observer").GetProperty("clientVersion").ValueKind
        );
        Assert.Equal(
            JsonValueKind.Null,
            unknown.GetProperty("observer").GetProperty("firmwareVersion").ValueKind
        );
        var near = ObserverNode(nodes, Convert.ToHexStringLower(other.PublicKey));
        Assert.False(near.GetProperty("actsAsObserver").GetBoolean());
        Assert.Equal(JsonValueKind.Null, near.GetProperty("observer").ValueKind);
    }

    [PgmqFact]
    public async Task Live_observer_changes_follow_committed_identity_and_newer_status_only()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var socket = await OpenLiveSocketAsync(gateway, token);
        const string operation = """
            subscription {
              meshObserverChanged {
                id publicKey name regionCode status lastStatusAt uptimeSeconds deviceUptimeSeconds
              }
            }
            """;
        await SubscribeLiveAsync(gateway, socket, "observer", operation, null, token);

        using var observer = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        var now = DateTimeOffset.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        async Task ReportStatus(string state, DateTimeOffset at)
        {
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. ObserverReports.Status(new(key, "Reporter"), state, at)],
                    $"meshcore/TST/{key}/status",
                    "ws://synthetic.invalid/mqtt",
                    now
                ),
                token
            );
            await using var db = database.CreateDbContext();
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }

        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1])),
            now,
            token
        );
        var created = (await NextLiveAsync(socket, "observer", token)).GetProperty(
            "meshObserverChanged"
        );
        Assert.Equal(key, created.GetProperty("publicKey").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("regionCode").ValueKind);
        Assert.Equal("UNKNOWN", created.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("lastStatusAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("uptimeSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("deviceUptimeSeconds").ValueKind);

        var pending = NextLiveAsync(socket, "observer", token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [2])),
            now.AddSeconds(1),
            token
        );
        await Assert.ThrowsAsync<TimeoutException>(() =>
            pending.WaitAsync(TimeSpan.FromMilliseconds(200), token)
        );

        await ReportStatus("online", now.AddSeconds(1));
        var online = (await pending).GetProperty("meshObserverChanged");
        Assert.Equal("Reporter", online.GetProperty("name").GetString());
        Assert.Equal("TST", online.GetProperty("regionCode").GetString());
        Assert.Equal("ONLINE", online.GetProperty("status").GetString());
        Assert.Equal(
            now.AddSeconds(1).ToUnixTimeMilliseconds(),
            online.GetProperty("lastStatusAt").GetDateTimeOffset().ToUnixTimeMilliseconds()
        );
        Assert.True(online.GetProperty("uptimeSeconds").GetInt64() >= 0);
        Assert.True(online.GetProperty("deviceUptimeSeconds").GetInt64() > 0);

        pending = NextLiveAsync(socket, "observer", token);
        await ReportStatus("online", now.AddSeconds(2));
        var heartbeat = (await pending).GetProperty("meshObserverChanged");
        Assert.Equal("ONLINE", heartbeat.GetProperty("status").GetString());
        Assert.Equal(
            now.AddSeconds(2).ToUnixTimeMilliseconds(),
            heartbeat.GetProperty("lastStatusAt").GetDateTimeOffset().ToUnixTimeMilliseconds()
        );

        pending = NextLiveAsync(socket, "observer", token);
        await ReportStatus("offline", now.AddSeconds(2));
        await ReportStatus("offline", now.AddSeconds(1));
        await ReportStatus("invalid", now.AddSeconds(3));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            pending.WaitAsync(TimeSpan.FromMilliseconds(200), token)
        );

        await ReportStatus("offline", now.AddSeconds(3));
        var offline = (await pending).GetProperty("meshObserverChanged");
        Assert.Equal("OFFLINE", offline.GetProperty("status").GetString());
        Assert.Equal(
            now.AddSeconds(3).ToUnixTimeMilliseconds(),
            offline.GetProperty("lastStatusAt").GetDateTimeOffset().ToUnixTimeMilliseconds()
        );
        Assert.Equal(JsonValueKind.Null, offline.GetProperty("uptimeSeconds").ValueKind);
        await CloseLiveSocketAsync(socket, token);
    }
}
