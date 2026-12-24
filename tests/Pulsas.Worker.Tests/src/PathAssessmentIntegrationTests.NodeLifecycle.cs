using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.TrafficGenerator;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [Theory]
    [InlineData("StaleAfter", "00:00:00")]
    [InlineData("StaleAfter", "30.00:00:00")]
    [InlineData("PendingAfter", "2.00:00:00")]
    [InlineData("GracePeriod", "-00:01:00")]
    [InlineData("GracePeriod", "invalid")]
    [InlineData("PendingAfter", "4000000.00:00:00")]
    public void Invalid_lifecycle_configuration_is_rejected(string field, string input)
    {
        Assert.Throws<InvalidOperationException>(() =>
            NodeLifecycleConfiguration.Read(key =>
                key == $"NodeLifecycle:Sensor:{field}" ? input : null
            )
        );
    }

    [Fact]
    public void Sensor_lifecycle_is_independent_and_requires_an_accepted_advert()
    {
        var policy = NodeLifecycleConfiguration.Read(key =>
            key switch
            {
                "NodeLifecycle:Sensor:StaleAfter" => "00:10:00",
                "NodeLifecycle:Sensor:PendingAfter" => "00:20:00",
                "NodeLifecycle:Sensor:GracePeriod" => "00:05:00",
                _ => null,
            }
        );
        var now = Instant.FromUnixTimeSeconds(1500);
        Assert.Equal(
            now,
            policy
                .Evaluate(NodeRole.Sensor, 0, false, now)
                .Match(
                    none: () => throw new InvalidOperationException(),
                    some: value => value.DeleteAt
                )
        );
        Assert.Equal(Duration.FromHours(50), policy.Repeater.StaleAfter);
        Assert.Equal(default, policy.Evaluate(null, 0, false, now));
        Assert.Equal(default, policy.Evaluate(NodeRole.Sensor, null, false, now));
        Assert.Equal(default, policy.Evaluate(NodeRole.Sensor, 0, true, now));
    }

    [PgmqFact]
    public async Task Node_lifecycle_uses_signed_time_and_keeps_stale_forwarding_visible()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new LifecycleClock { Now = Instant.FromDateTimeOffset(at) };
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var http = LiveHttpClient(gateway);
        await using var db = database.CreateDbContext();
        Task<Guid> Send(byte[] packet, DateTimeOffset arrival) =>
            ReceiveAndProcessAsync(database, observer, packet, arrival, token);
        byte[] Generated(DateTimeOffset sample) =>
            Convert.FromHexString(ObserverReports.CreateAdvert(relay, 1, sample));
        async Task<Guid> Id(AdvertSigningKey key)
        {
            var bytes = key.PublicKey.ToArray();
            return await db
                .MeshNodes.Where(n => n.PublicKey == bytes)
                .Select(n => n.Id)
                .SingleAsync(token);
        }
        async Task<JsonElement> Read(Guid id, DateTimeOffset now)
        {
            clock.Now = Instant.FromDateTimeOffset(now);
            var response = await PostGraphqlQueryAsync(
                http,
                "query($id: ID!) { meshNodeById(id: $id) { lifecycle { asOf advertAt staleAt pendingAt deleteAt state } } }",
                new { id },
                token
            );
            Assert.False(response.TryGetProperty("errors", out _), response.ToString());
            return response
                .GetProperty("data")
                .GetProperty("meshNodeById")
                .GetProperty("lifecycle");
        }
        await Send(SignedAdvert(observer, at), at);
        var station = await Id(observer);
        foreach (var role in Enum.GetValues<NodeRole>())
        {
            using var other = AdvertSigningKey.Generate();
            var isRelay = role == NodeRole.Repeater;
            await Send(isRelay ? Generated(at) : SignedAdvert(other, at, role), at.AddMinutes(2));
            var id = await Id(isRelay ? relay : other);
            var stale = role == NodeRole.Client ? at.AddDays(30) : at.AddHours(50);
            var pending = at.AddDays(role == NodeRole.Client ? 90 : 30);
            var due = pending.AddDays(14);
            foreach (
                var (threshold, before, after) in new[]
                {
                    (stale, "ACTIVE", "STALE"),
                    (pending, "STALE", "PENDING_DELETION"),
                    (due, "PENDING_DELETION", "DELETION_DUE"),
                }
            )
            {
                foreach (var offset in new[] { -1, 0, 1 })
                {
                    var now = threshold.AddMilliseconds(offset);
                    var schedule = await Read(id, now);
                    Assert.Equal(
                        offset < 0 ? before : after,
                        schedule.GetProperty("state").GetString()
                    );
                    Assert.Equal(now, schedule.GetProperty("asOf").GetDateTimeOffset());
                    Assert.Equal(at, schedule.GetProperty("advertAt").GetDateTimeOffset());
                    Assert.Equal(stale, schedule.GetProperty("staleAt").GetDateTimeOffset());
                    Assert.Equal(pending, schedule.GetProperty("pendingAt").GetDateTimeOffset());
                    Assert.Equal(due, schedule.GetProperty("deleteAt").GetDateTimeOffset());
                }
            }
        }
        Assert.Equal(JsonValueKind.Null, (await Read(station, at.AddDays(105))).ValueKind);
        var relayId = await Id(relay);
        var forwarded = await Send(
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1],
                    relay.PublicKey.AsSpan(..2),
                    2
                )
            ),
            at.AddDays(3)
        );
        Assert.True(
            await db.ResolvedHops.AnyAsync(
                h => h.ReceptionId == forwarded && h.NodeId == relayId,
                token
            )
        );
        Assert.Equal(
            "STALE",
            (await Read(relayId, at.AddDays(3))).GetProperty("state").GetString()
        );
        var grace = at.AddDays(35);
        await Send(Generated(at), grace);
        await Send(Generated(at.AddSeconds(-1)), grace);
        var forged = Generated(grace);
        forged[^1] ^= 1;
        await Send(forged, grace);
        await Send(Generated(grace.AddMinutes(6)), grace);
        var pendingRelay = await Read(relayId, grace);
        Assert.Equal(at, pendingRelay.GetProperty("advertAt").GetDateTimeOffset());
        Assert.Equal("PENDING_DELETION", pendingRelay.GetProperty("state").GetString());
        if (Environment.GetEnvironmentVariable("PULSAS_LIFECYCLE_WEB_SMOKE") == "1")
        {
            await RunWebSmokeAsync(
                gateway.Urls.Single(),
                "lifecycle-live-smoke.mjs",
                relayId,
                token
            );
        }
        await Send(Generated(grace), grace);
        var restored = await Read(relayId, grace);
        Assert.Equal("ACTIVE", restored.GetProperty("state").GetString());
        Assert.Equal(grace.AddDays(44), restored.GetProperty("deleteAt").GetDateTimeOffset());
    }

    private class LifecycleClock : IClock
    {
        public Instant Now { get; set; }

        public Instant GetCurrentInstant() => Now;
    }
}
