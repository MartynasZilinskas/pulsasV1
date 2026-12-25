using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private const int ReceptionBaselineDays = 3;
    private const int ReceptionPayloadCount = 12;
    private const int ReceptionPerHour = 12;

    [PgmqFact]
    public async Task Observer_reception_drop_opens_one_finding_with_baseline_and_peer_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var firstPeer = AdvertSigningKey.Generate();
        using var secondPeer = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(
            database,
            now,
            candidate,
            [firstPeer, secondPeer],
            token,
            candidateNoiseFloor: -110
        );
        // Real flood traffic carries new payloads rather than replaying historical
        // content. Peer co-hearing is established by the baseline; current activity
        // must still count when the peers hear entirely novel payloads.
        var novel = await CreateReceptionPayloadsAsync(database, ReceptionPayloadCount, token);
        var current = seed with { Payloads = novel };
        await SeedReceptionHourAsync(
            database,
            current,
            seed.CandidateId,
            0,
            seed.PeerIds,
            ReceptionPerHour,
            null,
            0,
            now - Duration.FromHours(2),
            token
        );
        await SeedReceptionHourAsync(
            database,
            current,
            seed.CandidateId,
            0,
            seed.PeerIds,
            ReceptionPerHour,
            null,
            0,
            now - Duration.FromHours(1),
            token
        );
        await CompactReceptionHourAsync(database, now - Duration.FromHours(2), now, token);
        await CompactReceptionHourAsync(database, now - Duration.FromHours(1), now, token);

        await RunReceptionCheckAsync(database, now, token);
        // A repeated check with the same evidence must not duplicate the occurrence.
        await RunReceptionCheckAsync(database, now, token);

        var finding = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.Equal(seed.CandidateId, finding.ObserverId);
        Assert.True(finding.Open == true);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Equal(now - Duration.FromHours(2), finding.From);
        Assert.Equal(now, finding.To);
        Assert.Equal(
            now - Duration.FromHours(2) - Duration.FromDays(ReceptionBaselineDays),
            finding.BaselineFrom
        );
        Assert.Equal(now - Duration.FromDays(1), finding.BaselineTo);
        Assert.Equal(ReceptionBaselineDays, finding.BaselineDays);
        Assert.Equal(0, finding.Receptions);
        Assert.Equal(2 * ReceptionPerHour, finding.ExpectedReceptions);
        Assert.Equal(2, finding.PeerCount);
        Assert.Equal(2 * 2 * ReceptionPerHour, finding.PeerReceptions);
        Assert.Equal(-110, finding.NoiseFloor);
        Assert.Null(finding.MinimumRssi);
        Assert.Null(finding.MaximumRssi);
        Assert.False(finding.InsufficientEvidence);

        // A late arrival makes the newest hour incomplete. The detector keeps the last
        // confirmed state instead of treating the missing measurement as zero.
        await using (var db = database.CreateDbContext())
        {
            AddReception(
                db,
                seed.BrokerId,
                seed.CandidateId,
                null,
                now - Duration.FromMinutes(1),
                rssi: -80
            );
            await db.SaveChangesAsync(token);
        }
        await RunReceptionCheckAsync(database, now, token);
        var unchanged = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.Equal(now, unchanged.CheckedAt);
        // Missing current coverage is uncertain, never a measured zero.
        Assert.True(unchanged.InsufficientEvidence);
        // After the corrected hour is compacted again, the same occurrence is updated.
        await CompactReceptionHourAsync(database, now - Duration.FromHours(1), now, token);
        await RunReceptionCheckAsync(database, now, token);
        var corrected = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.Equal(1, corrected.Receptions);
        Assert.Equal(now, corrected.DetectedAt);
        Assert.Equal(now, corrected.CheckedAt);

        // Once the status feed goes quiet an older occurrence is deferred to the
        // missing report check, not re-evaluated or resolved here.
        await RunReceptionCheckAsync(database, now + Duration.FromMinutes(10), token);
        var deferred = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.Equal(now, deferred.CheckedAt);
        Assert.True(deferred.Open == true);
        Assert.Null(deferred.RecoveredAt);

        // Entirely empty hours have no hourly row at all. The open occurrence still
        // becomes uncertain rather than staying a confirmed warning.
        var empty = now + Duration.FromHours(3);
        await SeedReceptionStatusAsync(database, candidate, empty, null, token);
        await RunReceptionCheckAsync(database, empty, token);
        var unmeasured = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.True(unmeasured.Open == true);
        Assert.True(unmeasured.InsufficientEvidence);
        Assert.Equal(empty, unmeasured.CheckedAt);
    }

    [PgmqFact]
    public async Task Observer_reception_quiet_region_is_insufficient_evidence_and_a_new_observer_has_no_baseline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var firstPeer = AdvertSigningKey.Generate();
        using var secondPeer = AdvertSigningKey.Generate();
        using var bystander = AdvertSigningKey.Generate();
        using var newcomer = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(
            database,
            now,
            candidate,
            [firstPeer, secondPeer],
            token
        );
        var newcomerId = await SeedReceptionStatusAsync(database, newcomer, now, null, token);
        var bystanderId = await SeedReceptionStatusAsync(database, bystander, now, null, token);
        // The peers never hear the payloads they usually share in the recent hours,
        // while an unrelated observer still supplies traffic. The region is quiet.
        foreach (var start in new[] { now - Duration.FromHours(2), now - Duration.FromHours(1) })
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                0,
                seed.PeerIds,
                0,
                bystanderId,
                ReceptionPerHour,
                start,
                token
            );
            await CompactReceptionHourAsync(database, start, now, token);
        }
        await RunReceptionCheckAsync(database, now, token);

        var rows = await ReceptionFindingsAsync(database, token);
        var quietFinding = Assert.Single(rows, finding => finding.ObserverId == seed.CandidateId);
        Assert.True(quietFinding.Open == true);
        Assert.Null(quietFinding.RecoveredAt);
        Assert.True(quietFinding.InsufficientEvidence);
        Assert.Equal(0, quietFinding.PeerCount);
        Assert.Equal(0, quietFinding.PeerReceptions);
        Assert.Equal(0, quietFinding.Receptions);
        Assert.Equal(2 * ReceptionPerHour, quietFinding.ExpectedReceptions);
        Assert.Equal(ReceptionBaselineDays, quietFinding.BaselineDays);
        // The newcomer has no comparable history, so it raises nothing.
        Assert.DoesNotContain(rows, finding => finding.ObserverId == newcomerId);
    }

    [PgmqFact]
    public async Task Observer_reception_recovery_needs_two_healthy_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var firstPeer = AdvertSigningKey.Generate();
        using var secondPeer = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(
            database,
            now,
            candidate,
            [firstPeer, secondPeer],
            token
        );
        foreach (var offset in new[] { 2, 1 })
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                0,
                seed.PeerIds,
                ReceptionPerHour,
                null,
                0,
                now - Duration.FromHours(offset),
                token
            );
            await CompactReceptionHourAsync(database, now - Duration.FromHours(offset), now, token);
        }
        await RunReceptionCheckAsync(database, now, token);
        Assert.Single(await ReceptionFindingsAsync(database, token));

        // One healthy hour next to the dropped hour keeps the occurrence open.
        var single = now + Duration.FromHours(1);
        await SeedReceptionHourAsync(
            database,
            seed,
            seed.CandidateId,
            ReceptionPerHour,
            seed.PeerIds,
            ReceptionPerHour,
            null,
            0,
            single - Duration.FromHours(1),
            token
        );
        await CompactReceptionHourAsync(database, single - Duration.FromHours(1), single, token);
        await SeedReceptionStatusAsync(database, candidate, single, null, token);
        await RunReceptionCheckAsync(database, single, token);
        var pending = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.True(pending.Open == true);
        Assert.Null(pending.RecoveredAt);
        Assert.Equal(single, pending.CheckedAt);

        // Two consecutive healthy hours close the occurrence exactly once.
        var recovered = single + Duration.FromHours(1);
        await SeedReceptionHourAsync(
            database,
            seed,
            seed.CandidateId,
            ReceptionPerHour,
            seed.PeerIds,
            ReceptionPerHour,
            null,
            0,
            recovered - Duration.FromHours(1),
            token
        );
        await CompactReceptionHourAsync(
            database,
            recovered - Duration.FromHours(1),
            recovered,
            token
        );
        await SeedReceptionStatusAsync(database, candidate, recovered, null, token);
        await RunReceptionCheckAsync(database, recovered, token);
        await RunReceptionCheckAsync(database, recovered, token);

        var closed = Assert.Single(await ReceptionFindingsAsync(database, token));
        Assert.Null(closed.Open);
        Assert.Equal(recovered, closed.RecoveredAt);
        Assert.Equal(now, closed.DetectedAt);
        Assert.Equal(2 * ReceptionPerHour, closed.Receptions);
        Assert.Equal(2 * ReceptionPerHour, closed.ExpectedReceptions);
    }

    [PgmqFact]
    public async Task Observer_reception_baseline_needs_the_observers_own_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var peer = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(database, now, candidate, [peer], token);
        // Remove the observer's own rows for the oldest baseline day, as if it had not
        // existed then. Complete region hours alone are not its baseline.
        var oldest = now - Duration.FromHours(2) - Duration.FromDays(ReceptionBaselineDays);
        await using (var db = database.CreateDbContext())
        {
            var starts = new[] { oldest, oldest + Duration.FromHours(1) };
            var rows = await db
                .ObserverTrafficHours.Where(hour =>
                    hour.ObserverId == seed.CandidateId && starts.Contains(hour.Start)
                )
                .ToArrayAsync(token);
            db.ObserverTrafficHours.RemoveRange(rows);
            await db.SaveChangesAsync(token);
        }
        // The candidate hears nothing in the two current hours while its peer still
        // hears the usual traffic, which is exactly what a receiver fault looks like.
        foreach (var start in new[] { now - Duration.FromHours(2), now - Duration.FromHours(1) })
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                0,
                seed.PeerIds,
                ReceptionPerHour,
                null,
                0,
                start,
                token
            );
            await CompactReceptionHourAsync(database, start, now, token);
        }
        await RunReceptionCheckAsync(database, now, token);
        // Only two days carry the observer's own hours, so there is no baseline to drop
        // from and no fault is claimed.
        Assert.Empty(await ReceptionFindingsAsync(database, token));
    }

    [PgmqFact]
    public async Task Observer_reception_stable_keeps_uncertainty_until_peers_confirm()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var firstPeer = AdvertSigningKey.Generate();
        using var secondPeer = AdvertSigningKey.Generate();
        using var bystander = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(
            database,
            now,
            candidate,
            [firstPeer, secondPeer],
            token
        );
        var bystanderId = await SeedReceptionStatusAsync(database, bystander, now, null, token);
        // A quiet region raises an uncertain occurrence, not a warning.
        foreach (var start in new[] { now - Duration.FromHours(2), now - Duration.FromHours(1) })
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                0,
                seed.PeerIds,
                0,
                bystanderId,
                ReceptionPerHour,
                start,
                token
            );
            await CompactReceptionHourAsync(database, start, now, token);
        }
        await RunReceptionCheckAsync(database, now, token);
        Assert.True(
            Assert
                .Single(await ReceptionFindingsAsync(database, token), finding =>
                    finding.ObserverId == seed.CandidateId
                )
                .InsufficientEvidence
        );

        // Between a drop and full health there is no peer confirmation, so the
        // uncertainty must not be cleared or promoted to a warning.
        var partial = now + Duration.FromHours(2);
        foreach (
            var start in new[] { partial - Duration.FromHours(2), partial - Duration.FromHours(1) }
        )
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                ReceptionPerHour / 3,
                seed.PeerIds,
                0,
                bystanderId,
                ReceptionPerHour,
                start,
                token
            );
            await CompactReceptionHourAsync(database, start, partial, token);
        }
        await SeedReceptionStatusAsync(database, candidate, partial, null, token);
        await RunReceptionCheckAsync(database, partial, token);
        var uncertain = Assert.Single(await ReceptionFindingsAsync(database, token), finding =>
            finding.ObserverId == seed.CandidateId
        );
        Assert.True(uncertain.Open == true);
        Assert.True(uncertain.InsufficientEvidence);
        Assert.Equal(0, uncertain.PeerCount);

        // Habitual peers hearing fresh floods confirm the receiver fault.
        var confirmed = now + Duration.FromHours(4);
        foreach (
            var start in new[]
            {
                confirmed - Duration.FromHours(2),
                confirmed - Duration.FromHours(1),
            }
        )
        {
            await SeedReceptionHourAsync(
                database,
                seed,
                seed.CandidateId,
                0,
                seed.PeerIds,
                ReceptionPerHour,
                null,
                0,
                start,
                token
            );
            await CompactReceptionHourAsync(database, start, confirmed, token);
        }
        await SeedReceptionStatusAsync(database, candidate, confirmed, null, token);
        await RunReceptionCheckAsync(database, confirmed, token);
        var fault = Assert.Single(await ReceptionFindingsAsync(database, token), finding =>
            finding.ObserverId == seed.CandidateId
        );
        Assert.True(fault.Open == true);
        Assert.False(fault.InsufficientEvidence);
        Assert.Equal(2, fault.PeerCount);
        Assert.Equal(2 * 2 * ReceptionPerHour, fault.PeerReceptions);
    }

    [PgmqFact]
    public async Task Observer_reception_noise_floor_is_batched_per_observer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var first = AdvertSigningKey.Generate();
        using var second = AdvertSigningKey.Generate();
        using var firstPeer = AdvertSigningKey.Generate();
        using var secondPeer = AdvertSigningKey.Generate();
        using var bystander = AdvertSigningKey.Generate();
        var firstSeed = await SeedReceptionSceneAsync(
            database,
            now,
            first,
            [firstPeer],
            token,
            candidateNoiseFloor: -110
        );
        var secondSeed = await SeedReceptionSceneAsync(
            database,
            now,
            second,
            [secondPeer],
            token,
            candidateNoiseFloor: -95
        );
        var bystanderId = await SeedReceptionStatusAsync(database, bystander, now, null, token);
        var starts = new[] { now - Duration.FromHours(2), now - Duration.FromHours(1) };
        foreach (var start in starts)
        {
            await SeedReceptionHourAsync(
                database,
                firstSeed,
                firstSeed.CandidateId,
                0,
                firstSeed.PeerIds,
                0,
                bystanderId,
                ReceptionPerHour,
                start,
                token
            );
            await SeedReceptionHourAsync(
                database,
                secondSeed,
                secondSeed.CandidateId,
                0,
                secondSeed.PeerIds,
                0,
                bystanderId,
                ReceptionPerHour,
                start,
                token
            );
        }
        foreach (var start in starts)
        {
            await CompactReceptionHourAsync(database, start, now, token);
        }
        await RunReceptionCheckAsync(database, now, token);

        // Both observers are recorded from one batched read, each with its own noise
        // floor rather than another observer's value.
        var rows = await ReceptionFindingsAsync(database, token);
        var firstFinding = Assert.Single(rows, finding =>
            finding.ObserverId == firstSeed.CandidateId
        );
        var secondFinding = Assert.Single(rows, finding =>
            finding.ObserverId == secondSeed.CandidateId
        );
        Assert.True(firstFinding.InsufficientEvidence);
        Assert.True(secondFinding.InsufficientEvidence);
        Assert.Equal(-110, firstFinding.NoiseFloor);
        Assert.Equal(-95, secondFinding.NoiseFloor);
    }

    private record ReceptionSeed(Guid BrokerId, Guid CandidateId, Guid[] PeerIds, Guid[] Payloads);

    private static async Task<ReceptionSeed> SeedReceptionSceneAsync(
        TestDatabase database,
        Instant now,
        AdvertSigningKey candidate,
        AdvertSigningKey[] peers,
        CancellationToken token,
        double? candidateNoiseFloor = null
    )
    {
        var candidateId = await SeedReceptionStatusAsync(
            database,
            candidate,
            now,
            candidateNoiseFloor,
            token
        );
        var peerIds = new Guid[peers.Length];
        for (var index = 0; index < peers.Length; index++)
        {
            peerIds[index] = await SeedReceptionStatusAsync(
                database,
                peers[index],
                now,
                null,
                token
            );
        }
        var brokerId = Guid.CreateVersion7();
        var payloads = new Guid[ReceptionPayloadCount];
        await using var db = database.CreateDbContext();
        var broker = new StoredBroker
        {
            Id = brokerId,
            Name = "reception-test",
            Endpoint = $"ws://reception-{Guid.NewGuid():N}.invalid/mqtt",
            ModifiedAt = now,
        };
        db.Brokers.Add(broker);
        for (var index = 0; index < payloads.Length; index++)
        {
            var payload = Guid.NewGuid().ToByteArray();
            var content = new StoredPacketContent
            {
                Id = Guid.CreateVersion7(),
                Type = PacketType.RawCustom,
                Payload = payload,
                PayloadHash = SHA256.HashData(payload),
            };
            db.PacketContents.Add(content);
            payloads[index] = content.Id;
        }
        await db.SaveChangesAsync(token);
        // Three complete baseline days at every clock hour the recovery checks use.
        var from = now - Duration.FromHours(2);
        for (var offset = 1; offset <= ReceptionBaselineDays; offset++)
        {
            for (var hour = 0; hour < 6; hour++)
            {
                var start = from - Duration.FromDays(offset) + Duration.FromHours(hour);
                await SeedReceptionHourAsync(
                    database,
                    new(brokerId, candidateId, peerIds, payloads),
                    candidateId,
                    ReceptionPerHour,
                    peerIds,
                    ReceptionPerHour,
                    null,
                    0,
                    start,
                    token
                );
                await CompactReceptionHourAsync(database, start, now, token);
            }
        }
        return new(brokerId, candidateId, peerIds, payloads);
    }

    private static async Task<Guid[]> CreateReceptionPayloadsAsync(
        TestDatabase database,
        int count,
        CancellationToken token
    )
    {
        var ids = new Guid[count];
        await using var db = database.CreateDbContext();
        for (var index = 0; index < count; index++)
        {
            var payload = Guid.NewGuid().ToByteArray();
            var content = new StoredPacketContent
            {
                Id = Guid.CreateVersion7(),
                Type = PacketType.RawCustom,
                Payload = payload,
                PayloadHash = SHA256.HashData(payload),
            };
            db.PacketContents.Add(content);
            ids[index] = content.Id;
        }
        await db.SaveChangesAsync(token);
        return ids;
    }

    private static async Task SeedReceptionHourAsync(
        TestDatabase database,
        ReceptionSeed seed,
        Guid candidateId,
        int candidateCount,
        Guid[] peers,
        int peerCount,
        Guid? bystanderId,
        int bystanderCount,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        for (var index = 0; index < seed.Payloads.Length; index++)
        {
            var raw = Guid.NewGuid().ToByteArray();
            raw[0] = (byte)index;
            var hash = SHA256.HashData(raw);
            var packetId = Guid.CreateVersion7();
            db.MeshPackets.Add(
                new MeshPacket
                {
                    Id = packetId,
                    ContentId = seed.Payloads[index],
                    Type = PacketType.RawCustom,
                    RouteType = RouteType.Flood,
                    PacketHash = hash,
                    ShortHash = Base64Url.EncodeToString(hash),
                    PayloadHash = hash,
                    RawPacket = raw,
                    PathPrefixWidth = 1,
                }
            );
            if (index < candidateCount)
            {
                AddReception(db, seed.BrokerId, candidateId, packetId, start, -70);
            }
            if (index < peerCount)
            {
                foreach (var peer in peers)
                {
                    AddReception(db, seed.BrokerId, peer, packetId, start, -75);
                }
            }
            if (bystanderId is { } other && index < bystanderCount)
            {
                AddReception(db, seed.BrokerId, other, packetId, start, -80);
            }
        }
        await db.SaveChangesAsync(token);
    }

    private static void AddReception(
        TrackingDbContext db,
        Guid brokerId,
        Guid observerId,
        Guid? packetId,
        Instant arrivedAt,
        int rssi
    ) =>
        db.MeshPacketReceptions.Add(
            new MeshPacketReception
            {
                Id = Guid.CreateVersion7(),
                BrokerId = brokerId,
                ObserverId = observerId,
                RegionCode = "TST",
                PacketId = packetId,
                ArrivedAt = arrivedAt,
                AdvertRejectionProcessed = true,
                Signal = new() { Rssi = rssi, Snr = 8.5 },
            }
        );

    private static async Task CompactReceptionHourAsync(
        TestDatabase database,
        Instant start,
        Instant now,
        CancellationToken token
    )
    {
        var manager = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(Outcome.Completed, await manager.CompactAsync(new(start, now), token));
    }

    private static async Task<Guid> SeedReceptionStatusAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        Instant now,
        double? noiseFloor,
        CancellationToken token
    )
    {
        var key = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        await using var db = database.CreateDbContext();
        var status = new ObserverStatusManager(db, new FixedAssessmentClock(now));
        for (var minute = 4; minute >= 1; minute--)
        {
            var at = now - Duration.FromMinutes(minute);
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin = "reception",
                    origin_id = key,
                    status = "online",
                    timestamp = at.ToDateTimeOffset(),
                    stats = new { noise_floor = noiseFloor },
                }
            );
            await status.RecordStatusAsync(
                new([.. payload], new("mqtt", "TST", key, at.ToDateTimeOffset())),
                token
            );
        }
        var bytes = Convert.FromHexString(key);
        return await db
            .Observers.Where(row => row.PublicKey == bytes)
            .Select(row => row.Id)
            .SingleAsync(token);
    }

    private static Task RunReceptionCheckAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    ) =>
        new ObserverReceptionManager(database, new FixedAssessmentClock(now), new()).CheckAsync(
            now,
            token
        );

    private static async Task<ObserverReceptionFinding[]> ReceptionFindingsAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ObserverReceptionFindings.AsNoTracking()
            .OrderBy(finding => finding.DetectedAt)
            .ToArrayAsync(token);
    }
}
