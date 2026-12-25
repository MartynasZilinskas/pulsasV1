using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.Persistence;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private static IdentityDeletionManager Deletions(
        TestDatabase database,
        Instant now,
        string? policy = "NoCopies",
        IDbContextFactory<TrackingDbContext>? factory = null
    ) =>
        new(
            factory ?? database,
            new TrafficCompactionManager(database, new(), database.Policy),
            NodeLifecycleConfiguration.Read(_ => null),
            new(policy),
            new FixedAssessmentClock(now)
        );

    [PgmqFact]
    public async Task Identity_deletion_removes_full_discovery_responses_not_prefixes_and_refuses_shared_mentions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var target = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(target.PublicKey.AsSpan());
        var listener = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        byte[] Response(int length) =>
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.Control,
                    [0x92, 0, 1, 2, 3, 4, .. target.PublicKey[..length]]
                )
            );
        await ReceiveAndProcessAsync(database, observer, Response(32), at, token);
        var survivor = await ReceiveAndProcessAsync(database, observer, Response(8), at, token);
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        await using var db = database.CreateDbContext();
        Assert.Equal(survivor, (await db.MeshPacketReceptions.SingleAsync(token)).Id);
        Assert.Equal(Response(8), (await db.MeshPackets.SingleAsync(token)).RawPacket);
        var unrelated = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                type = "PACKET",
                direction = "rx",
                raw = Convert.ToHexString(Response(8)),
                note = key,
            }
        );
        await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
            new(
                Guid.NewGuid(),
                [.. unrelated],
                $"meshcore/TST/{listener}/packets",
                "ws://synthetic.invalid/mqtt",
                at.AddMinutes(1)
            ),
            token
        );
        async Task Refused()
        {
            var report = await AdminAsync(database, 2, ["delete", key], token);
            Assert.Contains("unrelated delivery evidence", report);
            await AdminAsync(
                database,
                2,
                ["delete", key, "--confirm", report.Split("Preview = ")[1][..64]],
                token
            );
        }
        await Refused();
        var processor = CreateProcessor(database, db);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        await Refused();
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        Assert.Equal(2, await db.ReceptionPathAssessments.CountAsync(token));
    }

    [PgmqFact]
    public async Task Identity_deletion_scrubs_compact_provenance_without_resolving_a_collision()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        using var target = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        var prefix = target.PublicKey[0];
        using var other = GenerateWithPrefix(prefix);
        using var third = GenerateWithPrefix(prefix);
        var key = Convert.ToHexStringLower(target.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var node in new[] { target, other, third })
        {
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(node, at), at, token);
        }
        for (var i = 0; i < 64; i++)
        {
            var later = at.AddSeconds(i);
            await ReceiveAndProcessAsync(
                database,
                target,
                SignedAdvert(advertiser, later),
                later,
                token
            );
        }
        var id = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(advertiser, at.AddMinutes(2), [prefix]),
            at.AddMinutes(2),
            token
        );
        await using var db = database.CreateDbContext();
        var row = db.ReceptionPathAssessments.Where(a => a.ReceptionId == id).Select(a => a.Result);
        using var storedFormat = System.Text.Json.JsonDocument.Parse(await row.SingleAsync(token));
        Assert.Equal(3, storedFormat.RootElement.GetProperty("Format").GetInt32());
        var start = HistoryRetention.Hour(Instant.FromDateTimeOffset(at.AddMinutes(2)));
        var traffic = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(
            ITrafficCompactionManager.Outcome.Completed,
            await traffic.CompactAsync(new(start, SystemClock.Instance.GetCurrentInstant()), token)
        );
        var candidate = (await ReadNodeIdAsync(database, target, token)).ToString();
        var details = db
            .ObserverTrafficHours.Where(h => h.Start == start)
            .Select(h => h.QualityDetail);
        Assert.Contains(await details.ToListAsync(token), json => json!.Contains(candidate));
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.DoesNotContain(key, await row.SingleAsync(token));
        using var assessment = await ReadAssessmentAsync(database, id, token);
        var hop = assessment.RootElement.GetProperty("Hops")[0];
        Assert.Equal("Ambiguous", hop.GetProperty("Outcome").GetString());
        Assert.Equal(2, hop.GetProperty("Candidates").GetArrayLength());
        Assert.DoesNotContain(candidate, Assert.Single(await details.ToListAsync(token))!);
        Assert.False(await db.ResolvedHops.AnyAsync(h => h.ReceptionId == id, token));
    }

    [PgmqFact]
    public async Task Identity_deletion_rechecks_a_fresh_advert_between_candidate_scan_and_exclusive_gate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddDays(-45);
        var now = Instant.FromDateTimeOffset(at.AddDays(44));
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        var gate = false;
        var reads = new TrafficReadInterceptor(command =>
            gate = command.CommandText.Contains("pg_advisory_xact_lock(")
        );
        var delivered = false;
        reads.BeforeRead = async (_, ct) =>
        {
            if (gate && !delivered)
            {
                delivered = true;
                var fresh = now.ToDateTimeOffset();
                await ReceiveAndProcessAsync(
                    database,
                    observer,
                    SignedAdvert(relay, fresh),
                    fresh,
                    ct
                );
            }
        };
        var deletion = Deletions(
            database,
            now,
            factory: new ChannelReadTestFactory(() => database.CreateDbContext(reads))
        );
        var result = await deletion.ExpireAsync(now, token);
        Assert.True(delivered);
        Assert.Equal(1, result.Deferred);
        await using var db = database.CreateDbContext();
        Assert.Equal(
            now.ToUnixTimeSeconds(),
            await db
                .MeshNodes.Where(n => n.LatestAdvertPacketId != null)
                .Select(n => n.AdvertMetadataTimestamp)
                .SingleAsync(token)
        );
    }

    [PgmqFact]
    public async Task Identity_deletion_detaches_reporter_but_removes_target_measurements_and_protected_packet()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var listener = AdvertSigningKey.Generate();
        using var sensor = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        var advert = AdvertCodec.CreateSigned(
            sensor,
            (uint)at.ToUnixTimeSeconds(),
            Convert.FromHexString("844100000f06ff")
        );
        var bytes = AdvertCodec
            .Encode(advert)
            .Match(
                left: _ => throw new InvalidOperationException(),
                right: payload =>
                    PacketCodec.Encode(
                        PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload)
                    )
            );
        await ReceiveAndProcessAsync(database, listener, bytes, at, token);
        await using var db = database.CreateDbContext();
        Assert.Equal(
            2,
            await db.DeviceMeasurements.CountAsync(m => m.ReporterNodeId != null, token)
        );
        async Task Delete(AdvertSigningKey identity)
        {
            var key = Convert.ToHexStringLower(identity.PublicKey.AsSpan());
            var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split(
                "Preview = "
            )[1][..64];
            await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        }
        await Delete(listener);
        Assert.Equal(
            2,
            await db.DeviceMeasurements.CountAsync(m => m.ReporterNodeId == null, token)
        );
        Assert.False(await db.MeshPacketReceptions.AnyAsync(token));
        Assert.Equal(bytes, (await db.MeshPackets.SingleAsync(token)).RawPacket);
        await Delete(sensor);
        Assert.False(await db.DeviceMeasurements.AnyAsync(token));
        Assert.False(await db.MeshPackets.AnyAsync(token));
        Assert.False(await db.PacketContents.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Identity_deletion_expiry_rechecks_pending_recovery_and_exempts_observers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        using var station = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddDays(-45);
        var now = Instant.FromUnixTimeSeconds(at.ToUnixTimeSeconds()) + Duration.FromDays(44);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(relay, at, NodeRole.RoomServer),
            at,
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(station, at, NodeRole.Sensor),
            at,
            token
        );
        await ReceiveAndProcessAsync(database, station, SignedAdvert(observer, at), at, token);
        await using var db = database.CreateDbContext();
        var deletion = Deletions(database, now);
        Assert.Equal(
            0,
            (await deletion.ExpireAsync(now - Duration.FromMilliseconds(1), token)).Removed
        );
        Assert.Equal(1, (await Deletions(database, now, null).ExpireAsync(now, token)).Deferred);
        var fresh = now.ToDateTimeOffset();
        await ReceiveAsync(
            database,
            observer,
            SignedAdvert(relay, fresh),
            Guid.NewGuid(),
            fresh,
            token
        );
        Assert.Equal(1, (await deletion.ExpireAsync(now, token)).Deferred);
        var processor = CreateProcessor(database, db);
        Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
        Assert.Equal(1, (await deletion.ExpireAsync(now, token)).Deferred);
        Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
        Assert.Equal(0, (await deletion.ExpireAsync(now, token)).Removed);
        var later = now + Duration.FromDays(44);
        Assert.Equal(1, (await Deletions(database, later).ExpireAsync(later, token)).Removed);
        Assert.Equal(2, await db.MeshNodes.CountAsync(token));
        Assert.Equal(2, await db.PacketContents.CountAsync(token));
        Assert.False(await db.IdentityPolicies.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Identity_deletion_preserves_another_observers_hearing_and_removes_candidate_references()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        using var station = GenerateExcludingPrefix(relay.PublicKey[0]);
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        var raw = SignedAdvertWithFirstHop(station, at, [relay.PublicKey[0]]);
        await ReceiveAndProcessAsync(database, relay, raw, at, token);
        var retained = await ReceiveAndProcessAsync(database, observer, raw, at, token);
        await using var db = database.CreateDbContext();
        Assert.Contains(
            key,
            (await ReadAssessmentAsync(database, retained, token)).RootElement.GetRawText()
        );
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.Equal(retained, (await db.MeshPacketReceptions.SingleAsync(token)).Id);
        Assert.Equal(raw, (await db.MeshPackets.SingleAsync(token)).RawPacket);
        Assert.DoesNotContain(
            key,
            (await ReadAssessmentAsync(database, retained, token)).RootElement.GetRawText()
        );
        Assert.Single(await db.Observers.ToListAsync(token));
        Assert.Single(await db.NeighbourObservations.ToListAsync(token));
        Assert.Single(await db.ObserverTrafficHours.ToListAsync(token));
        Assert.False(await db.ResolvedHops.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Identity_deletion_previews_and_removes_protected_adverts_and_queued_replay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Options = new();
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var raw = SignedAdvert(relay, at);
        await ReceiveAndProcessAsync(database, observer, raw, at, token);
        await using var db = database.CreateDbContext();
        async Task<string> Preview(string action) =>
            (await AdminAsync(database, 0, [action, key], token)).Split("Preview = ")[1][..64];
        var first = await Preview("delete");
        Assert.True(await db.MeshNodes.AnyAsync(n => n.LatestAdvertPacketId != null, token));
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at, token);
        await AdminAsync(database, 2, ["delete", key, "--confirm", first], token);
        var current = await Preview("delete");
        var output = await AdminAsync(database, 0, ["delete", key, "--confirm", current], token);
        Assert.Contains("QueueCopies = 3", output);
        Assert.False(await db.MeshNodes.AnyAsync(n => n.LatestAdvertPacketId != null, token));
        Assert.False(await db.PacketContents.AnyAsync(token));
        Assert.False(await db.MeshPackets.AnyAsync(token));
        Assert.False(await db.MeshPacketReceptions.AnyAsync(token));
        Assert.False(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );
        await ReceiveAndProcessAsync(database, observer, raw, at, token);
        Assert.True(await db.MeshNodes.AnyAsync(n => n.LatestAdvertPacketId != null, token));
        var block = await Preview("delete-and-block");
        await AdminAsync(database, 0, ["delete-and-block", key, "--confirm", block], token);
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at, token);
        Assert.False(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );
        Assert.True((await db.IdentityPolicies.SingleAsync(token)).Blocked);
        Assert.False(await db.PacketContents.AnyAsync(token));
    }
}
