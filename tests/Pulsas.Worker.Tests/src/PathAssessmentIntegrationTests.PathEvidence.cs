using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Quality_distinguishes_waiting_rejected_unknown_and_inactive_hops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var from = Instant.FromDateTimeOffset(at.AddSeconds(-1));
        var to = from + Duration.FromHours(1);
        var reads = new PathEvidenceManager(database, database.Policy);
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.Advert, [0x42], [1, 2], 2)
            ),
            at,
            token
        );
        var raw = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.RawCustom,
                [1, 2],
                [1, 2, 3, 4],
                2,
                [0, 0, 0, 0]
            )
        );
        await ReceiveAsync(database, observer, raw, Guid.CreateVersion7(), at.AddSeconds(1), token);
        await using var worker = database.CreateDbContext();
        var processor = CreateProcessor(database, worker);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        var before = await reads.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(new WidthQuality(2, 0, 0, 0, 0, 2, 0, 0, 1), Assert.Single(before.Widths));
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        var after = await reads.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(new WidthQuality(2, 0, 0, 0, 2, 0, 0, 0, 1), Assert.Single(after.Widths));
        var stricter = await new PathEvidenceManager(database, new(3)).ReadQualityAsync(
            new(from, to, [], [], []),
            token
        );
        Assert.Equal(new WidthQuality(2, 0, 0, 0, 0, 0, 2, 0, 1), Assert.Single(stricter.Widths));
        Assert.Empty(
            (await reads.ReadQualityAsync(new(from, to, [Guid.NewGuid()], [], []), token)).Widths
        );
        Assert.Empty(
            (await reads.ReadQualityAsync(new(from, to, [], ["OTHER"], []), token)).Widths
        );
    }

    [PgmqFact]
    public async Task Directed_evidence_keeps_hearings_branches_and_unresolved_gaps_separate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var a = AdvertSigningKey.Generate();
        using var b = GenerateExcludingPrefix(a.PublicKey[0]);
        using var c = GenerateExcludingPrefix(a.PublicKey[0], b.PublicKey[0]);
        using var gap = GenerateExcludingPrefix(a.PublicKey[0], b.PublicKey[0], c.PublicKey[0]);
        using var listener = AdvertSigningKey.Generate();
        var to = HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant());
        var from = to - Duration.FromHours(1);
        var at = from.ToDateTimeOffset();
        var advert = SignedAdvertWithName(a, at, NodeRole.Repeater, "North");
        await ReceiveAndProcessAsync(database, b, advert, at, token);
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvertWithName(b, at, NodeRole.Repeater, "South"),
            at,
            token
        );
        await ReceiveAndProcessAsync(
            database,
            listener,
            SignedAdvertWithName(c, at, NodeRole.Repeater, "East"),
            at,
            token
        );
        await ReceiveAndProcessAsync(database, listener, SignedAdvert(gap, at), at, token);
        await ReceiveAndProcessAsync(database, b, advert, at.AddMinutes(1), token);
        var aId = await ReadNodeIdAsync(database, a, token);
        var bId = await ReadNodeIdAsync(database, b, token);
        var cId = await ReadNodeIdAsync(database, c, token);
        static byte[] PathOf(params AdvertSigningKey[] keys) =>
            [.. keys.SelectMany(k => k.PublicKey.Take(2))];
        Assert.True(PacketCodec.TryDecode(advert, out var decoded));
        var viaB = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.Advert,
                decoded.Payload.AsSpan(),
                PathOf(b),
                2
            )
        );
        await ReceiveAndProcessAsync(database, listener, viaB, at.AddMinutes(2), token);
        var branch = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.RawCustom,
                [1, 2],
                PathOf(a, b, gap, c),
                2
            )
        );
        var branchId = await ReceiveAndProcessAsync(
            database,
            listener,
            branch,
            at.AddMinutes(3),
            token
        );
        using var saved = await ReadAssessmentAsync(database, branchId, token);
        Assert.Equal(
            new[] { "Resolved", "Resolved", "Unresolved", "Resolved" },
            saved
                .RootElement.GetProperty("Hops")
                .EnumerateArray()
                .Select(h => h.GetProperty("Outcome").GetString())
        );
        var reads = new PathEvidenceManager(database, database.Policy);
        var links = await reads.ReadNeighboursAsync(new(bId, from, to), token);
        Assert.DoesNotContain(links, l => l.FromId == cId || l.ToId == Option.Some(cId));
        Assert.All(links, link => Assert.False(link.Reciprocal));
        var incoming = links.Where(l => l.FromId == aId).ToArray();
        Assert.Equal(3, incoming.Length);
        var direct = incoming.Single(l => l.Evidence == Evidence.DirectAdvert);
        Assert.Equal(2, direct.ReceptionCount);
        Assert.Equal(1, direct.ActiveHours);
        Assert.Equal(1, direct.ActiveDays);
        Assert.Equal(from, direct.FirstAt);
        Assert.Equal(from + Duration.FromMinutes(1), direct.LastAt);
        Assert.Equal(Option.Some(8.5), direct.AverageSnr);
        Assert.Equal(Option.Some(-75d), direct.AverageRssi);
        Assert.Equal(2, direct.RssiCount);
        Assert.All(incoming.Where(l => l.Evidence != Evidence.DirectAdvert), l =>
        {
            Assert.Equal(1, l.ReceptionCount);
            Assert.Equal(Option<double>.None, l.AverageSnr);
            Assert.Equal(0, l.RssiCount);
        });
        var receiver = Assert.Single(links, l => l.FromId == bId);
        Assert.Equal(Evidence.DirectAdvert, receiver.Evidence);
        Assert.NotEqual(Option<Guid>.None, receiver.ListenerId);
        var repeated = Assert.Single(
            await reads.ReadNeighboursAsync(
                new(aId, from + Duration.FromSeconds(1), from + Duration.FromMinutes(2)),
                token
            )
        );
        Assert.Equal(1, repeated.ReceptionCount);
        Assert.Equal(direct.LastAt, repeated.FirstAt);

        await using var db = database.CreateDbContext();
        var observerId = await db
            .MeshPacketReceptions.Where(r => r.Id == branchId)
            .Select(r => r.ObserverId)
            .SingleAsync(token);
        var quality = await reads.ReadQualityAsync(
            new(from + Duration.FromMinutes(3), to, [observerId], ["TST"], []),
            token
        );
        Assert.Equal(new WidthQuality(2, 3, 0, 1, 0, 0, 0, 0, 0), Assert.Single(quality.Widths));
        await ReceiveAndProcessAsync(
            database,
            a,
            SignedAdvert(b, at.AddMinutes(4)),
            at.AddMinutes(4),
            token
        );
        var reciprocal = await reads.ReadNeighboursAsync(new(aId, from, to), token);
        Assert.Equal(4, reciprocal.Length);
        Assert.All(reciprocal, l => Assert.True(l.Reciprocal));

        // The newly competing prefix is ambiguous on a later branch without supporting
        // evidence, not on the saved C -> listener hearing above.
        db.MeshNodes.Add(NearKeyNode(c.PublicKey, 2, "East alternative"));
        await db.SaveChangesAsync(token);
        await ReceiveAndProcessAsync(
            database,
            b,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], PathOf(c), 2)
            ),
            at.AddMinutes(5),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            b,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1, 2], [c.PublicKey[0]])
            ),
            at.AddMinutes(6),
            token
        );

        var traffic = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(
            ITrafficCompactionManager.Outcome.Completed,
            await traffic.CompactAsync(new(from, to), token)
        );
        Assert.Equal<Link>(reciprocal, await reads.ReadNeighboursAsync(new(aId, from, to), token));
        await using var gateway = BuildLiveGateway(database);
        await StartLiveGatewayAsync(gateway, token);
        using var http = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            http,
            """
            query ($id: ID!, $from: Instant!, $to: Instant!) {
              meshNodeNeighbours(nodeId:$id,from:$from,to:$to) {
                fromId toId listenerId evidence reciprocal firstAt lastAt activeHours activeDays receptionCount averageRssi averageSnr snrCount rssiCount
              }
              meshPathQuality(from:$from,to:$to,regionCode:"TST") {
                widths { width resolved ambiguous unresolved unknown excluded unsupported pending rejected }
                regions observers collisions { width prefix ambiguous candidateIds catalogueIds }
              }
            }
            """,
            new
            {
                id = aId,
                from = at.UtcDateTime,
                to = at.AddHours(1).UtcDateTime,
            },
            token
        );
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var data = result.GetProperty("data");
        Assert.Equal(4, data.GetProperty("meshNodeNeighbours").GetArrayLength());
        Assert.Equal(
            1,
            data.GetProperty("meshPathQuality")
                .GetProperty("widths")[1]
                .GetProperty("unresolved")
                .GetInt64()
        );
        var collision = Assert.Single(
            data.GetProperty("meshPathQuality").GetProperty("collisions").EnumerateArray()
        );
        Assert.Equal(1, collision.GetProperty("ambiguous").GetInt64());
        Assert.Equal(2, collision.GetProperty("candidateIds").GetArrayLength());
        if (Environment.GetEnvironmentVariable("PULSAS_EVIDENCE_WEB_SMOKE") == "1")
        {
            await RunWebSmokeAsync(gateway.Urls.Single(), "evidence-live-smoke.mjs", aId, token);
        }
        await gateway.StopAsync(token);
        db.MeshNodes.Add(NearKeyNode(b.PublicKey, 2, "new collision"));
        await db.SaveChangesAsync(token);
        var changed = await reads.ReadNeighboursAsync(new(aId, from, to), token);
        Assert.DoesNotContain(changed, l => l.Evidence == Evidence.AdvertFirstHop);
        Assert.Contains(changed, l => l.Evidence == Evidence.ConsecutiveHops);
        var after = await reads.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(0, after.Collisions.Single(row => row.CatalogueIds.Contains(bId)).Ambiguous);
        Assert.Equal(4, after.Widths.Single(w => w.Width == 2).Resolved);
    }
}
