using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Packets;
using Xunit;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Distant_link_records_a_new_distant_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var observed = scene.RecentStarts.Take(6).ToArray();
        await AddDistantLinkHoursAsync(
            database,
            observed,
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(await db.DistantLinkFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(scene.FromId, finding.FromNodeId);
        Assert.Equal(scene.ToId, finding.ToNodeId);
        Assert.Equal(LinkEvidenceKind.ConsecutiveHops, finding.Evidence);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.False(finding.HistoryUnknown);
        Assert.Equal(168, finding.PriorCoveredHours);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
        Assert.Equal(observed[0] + Duration.FromMinutes(10), finding.FirstObserved);
        Assert.Equal(observed[^1] + Duration.FromMinutes(20), finding.LastObserved);
        Assert.Equal(observed.Length * 5, finding.Receptions);
        Assert.Equal(observed.Length, finding.ActiveHours);
        Assert.Equal(100, finding.ThresholdKm);
        Assert.InRange(finding.DistanceKm, 126, 129);
        Assert.Equal("Stored registry", finding.FromLocationSource);
        Assert.Equal("Stored registry", finding.ToLocationSource);
    }

    [PgmqFact]
    public async Task Distant_link_familiar_long_route_is_not_an_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            AddDistantLinkHours(
                db,
                scene.BaselineStarts.Take(12).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.DistantLinkFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Distant_link_familiar_pair_ignores_changed_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            AddDistantLinkHours(
                db,
                scene.BaselineStarts.Take(12).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            // The same directed pair is now seen through a first hop. Novelty is the
            // pair, not the evidence kind that presents it.
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                scene.ToKey[..database.Policy.MinimumBytes]
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.DistantLinkFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Distant_link_changed_evidence_keeps_presentation_and_recomputes_counts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddDistantLinkHoursAsync(
            database,
            [scene.RecentStarts[1]],
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            // Late evidence arrives after the hours were already checked, including an
            // earlier observation. It covers two hours with a different kind, which
            // must not replace the presentation or lose the true first observation.
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(2).ToArray(),
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                scene.ToKey[..database.Policy.MinimumBytes]
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.Equal(LinkEvidenceKind.ConsecutiveHops, finding.Evidence);
        Assert.Equal(scene.RecentStarts[0] + Duration.FromMinutes(10), finding.FirstObserved);
        Assert.Equal(scene.RecentStarts[1] + Duration.FromMinutes(20), finding.LastObserved);
        Assert.Equal(15, finding.Receptions);
        Assert.Equal(2, finding.ActiveHours);
    }

    [PgmqFact]
    public async Task Distant_link_multi_prefix_counts_distinct_hours_and_sums_receptions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var twoByte = scene.ToKey[..database.Policy.MinimumBytes];
        var threeByte = scene.ToKey[..(database.Policy.MinimumBytes + 1)];
        await using (var db = database.CreateDbContext())
        {
            // Three rows resolve to the same directed pair in one UTC hour. The hour
            // counts once while every reception is summed.
            AddDistantLinkHours(
                db,
                [scene.RecentStarts[0]],
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                twoByte
            );
            AddDistantLinkHours(
                db,
                [scene.RecentStarts[0]],
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                threeByte
            );
            AddDistantLinkHours(
                db,
                [scene.RecentStarts[0]],
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            AddDistantLinkHours(
                db,
                [scene.RecentStarts[1]],
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                twoByte
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.Equal(LinkEvidenceKind.AdvertFirstHop, finding.Evidence);
        Assert.Equal(2, finding.ActiveHours);
        Assert.Equal(20, finding.Receptions);
        Assert.Equal(scene.RecentStarts[0] + Duration.FromMinutes(10), finding.FirstObserved);
        Assert.Equal(scene.RecentStarts[1] + Duration.FromMinutes(20), finding.LastObserved);
    }

    [PgmqFact]
    public async Task Distant_link_expiry_ignores_unresolved_endpoint_activity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        // Only the destination has a resolved eligible direction. The source has raw
        // rows, but their first-hop prefix is ambiguous and cannot prove activity.
        await RollDistantCoveredDayAsync(database, scene, later, 24, token, fromActivity: false);
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(DistantNode(Guid.CreateVersion7(), 27.4, 55, PublicKey(0xAB, 0xCD)));
            db.MeshNodes.Add(DistantNode(Guid.CreateVersion7(), 27.6, 55, PublicKey(0xAB, 0xCD)));
            var dayFrom = HistoryRetention.Hour(later) - Duration.FromHours(24);
            AddDistantLinkHours(
                db,
                Enumerable
                    .Range(0, 24)
                    .Select(hour => dayFrom + Duration.FromHours(hour))
                    .ToArray(),
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                [0xAB, 0xCD]
            );
            await db.SaveChangesAsync(token);
        }
        await NewDistantLinkDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
    }

    [PgmqFact]
    public async Task Distant_link_missing_position_is_not_an_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token, targetPosition: false);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.DistantLinkFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Distant_link_ambiguous_first_hop_is_not_an_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(DistantNode(Guid.CreateVersion7(), 27.4, 55, PublicKey(0xAB, 0xCD)));
            db.MeshNodes.Add(DistantNode(Guid.CreateVersion7(), 27.6, 55, PublicKey(0xAB, 0xCD)));
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                [0xAB, 0xCD]
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.DistantLinkFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Distant_link_history_unknown_is_reported_without_rejecting_the_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token, baselineHours: 100);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.DistantLinkFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.True(finding.HistoryUnknown);
        Assert.Equal(100, finding.PriorCoveredHours);
    }

    [PgmqFact]
    public async Task Distant_link_local_typical_distance_raises_the_floor()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        Guid nearId;
        Guid farId;
        await using (var db = database.CreateDbContext())
        {
            for (var index = 0; index < 8; index++)
            {
                var routeId = Guid.CreateVersion7();
                db.MeshNodes.Add(
                    DistantNode(routeId, 27.5, 55, PublicKey((byte)(0x40 + index), 0x50))
                );
                AddDistantLinkHours(
                    db,
                    [scene.BaselineStarts[index * 3]],
                    LinkEvidenceKind.ConsecutiveHops,
                    scene.FromId,
                    routeId
                );
            }
            nearId = Guid.CreateVersion7();
            farId = Guid.CreateVersion7();
            db.MeshNodes.Add(DistantNode(nearId, 27.05, 55, PublicKey(0x61, 0x71)));
            db.MeshNodes.Add(DistantNode(farId, 27.8, 55, PublicKey(0x62, 0x72)));
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(4).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                nearId
            );
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(4).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                farId
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.DistantLinkFindings.ToArrayAsync(token));
        Assert.Equal(farId, finding.ToNodeId);
        Assert.InRange(finding.ThresholdKm, 158, 161);
        Assert.True(finding.DistanceKm > finding.ThresholdKm);
    }

    [PgmqFact]
    public async Task Distant_link_location_source_distinguishes_verified_advert_from_registry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddVerifiedAdvertLocationAsync(database, scene.FromId, 55.0, 25.0, now, token);
        await using (var db = database.CreateDbContext())
        {
            // The drawer stores a real location, but SourceType is not proof of where
            // the coordinate came from.
            await db
                .MeshNodes.Where(node => node.Id == scene.FromId)
                .ExecuteUpdateAsync(
                    update =>
                        update.SetProperty(node => node.SourceType, MeshNodeSourceType.MeshCoreMap),
                    token
                );
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.DistantLinkFindings.ToArrayAsync(token));
        Assert.Equal("Verified advert", finding.FromLocationSource);
        Assert.Equal("Stored registry", finding.ToLocationSource);
    }

    [PgmqFact]
    public async Task Distant_link_expires_after_a_covered_day_while_both_ends_remain_active()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var observed = scene.RecentStarts.Take(6).ToArray();
        await AddDistantLinkHoursAsync(
            database,
            observed,
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        DistantLinkFinding detected;
        await using (var db = database.CreateDbContext())
        {
            detected = await db.DistantLinkFindings.SingleAsync(token);
            Assert.True(detected.Open);
        }

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(database, scene, later, 24, token);
        await NewDistantLinkDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        // Expiry preserves the observation's detection history.
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(detected.FirstObserved, finding.FirstObserved);
        Assert.Equal(detected.LastObserved, finding.LastObserved);
        Assert.Equal(detected.Receptions, finding.Receptions);
        Assert.Equal(detected.ActiveHours, finding.ActiveHours);
        Assert.Equal(detected.DistanceKm, finding.DistanceKm);
        Assert.Equal("Stored registry", finding.FromLocationSource);
    }

    [PgmqFact]
    public async Task Distant_link_gap_in_the_recent_day_does_not_expire_the_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(database, scene, later, 23, token);
        await NewDistantLinkDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Distant_link_repeated_check_does_not_recount_the_same_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.Equal(30, finding.Receptions);
        Assert.Equal(6, finding.ActiveHours);
        Assert.Equal(now, finding.DetectedAt);
    }

    [PgmqFact]
    public async Task Distant_link_threshold_ignores_unrelated_sources_in_the_same_page()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var unrelatedId = Guid.CreateVersion7();
        var unrelatedTarget = Guid.CreateVersion7();
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(DistantNode(unrelatedId, 30.0, 55.0, PublicKey(0x31, 0x41)));
            db.MeshNodes.Add(DistantNode(unrelatedTarget, 32.5, 55.0, PublicKey(0x32, 0x42)));
            for (var index = 0; index < 8; index++)
            {
                var routeId = Guid.CreateVersion7();
                db.MeshNodes.Add(
                    DistantNode(routeId, 32.5, 55.0, PublicKey((byte)(0x50 + index), 0x60))
                );
                AddDistantLinkHours(
                    db,
                    [scene.BaselineStarts[index * 3]],
                    LinkEvidenceKind.ConsecutiveHops,
                    unrelatedId,
                    routeId
                );
            }
            // The unrelated source is in the same page because it has recent evidence.
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(4).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                unrelatedId,
                unrelatedTarget
            );
            AddDistantLinkHours(
                db,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            await db.SaveChangesAsync(token);
        }

        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(
            await assert
                .DistantLinkFindings.Where(row => row.FromNodeId == scene.FromId)
                .ToArrayAsync(token)
        );
        Assert.Equal(scene.ToId, finding.ToNodeId);
        Assert.Equal(100, finding.ThresholdKm);
    }

    [PgmqFact]
    public async Task Distant_link_unknown_history_does_not_upgrade_when_its_own_hours_slide_into_prior()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token, baselineHours: 100);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        for (var day = 1; day <= 2; day++)
        {
            var later = now + Duration.FromHours(24 * day);
            var dayFrom = HistoryRetention.Hour(later) - Duration.FromHours(24);
            await RollDistantCoveredDayAsync(database, scene, later, 24, token);
            await AddDistantLinkHoursAsync(
                database,
                Enumerable.Range(0, 6).Select(hour => dayFrom + Duration.FromHours(hour)).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId,
                token
            );
            await NewDistantLinkDetector(database, new FixedAssessmentClock(later))
                .CheckAsync(later, token);
        }

        await using var assert = database.CreateDbContext();
        var finding = await assert.DistantLinkFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.HistoryUnknown);
        Assert.Equal(100, finding.PriorCoveredHours);
        // Rolling counts describe only the latest 24-hour window, so each day's six
        // observed hours replace the previous window instead of accumulating.
        Assert.Equal(6 * 5, finding.Receptions);
        Assert.Equal(6, finding.ActiveHours);
    }

    // The parent workflow uses this helper to seed one new distant direction and
    // then runs the real detector itself.
    private static async Task<(Guid From, Guid To)> SeedDistantLinkSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await AddDistantLinkHoursAsync(
            database,
            scene.RecentStarts.Take(6).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        return (scene.FromId, scene.ToId);
    }

    private static DistantLinkManager NewDistantLinkDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy? policy = null
    ) => new(database, clock, policy ?? database.Policy);

    private record DistantLinkScene(
        Guid FromId,
        Guid ToId,
        Guid NetworkObserverId,
        byte[] FromKey,
        byte[] ToKey,
        Guid FromActivityId,
        Guid ToActivityId,
        byte[] FromActivityKey,
        byte[] ToActivityKey,
        Instant End,
        Instant RecentFrom,
        Instant[] RecentStarts,
        Instant[] BaselineStarts
    );

    private static async Task<DistantLinkScene> SeedDistantLinkSceneAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token,
        bool targetPosition = true,
        int baselineHours = 168
    )
    {
        var end = HistoryRetention.Hour(now);
        var recentFrom = end - Duration.FromHours(24);
        var baselineFrom = recentFrom - Duration.FromHours(168);
        var recentStarts = Enumerable
            .Range(0, 24)
            .Select(hour => recentFrom + Duration.FromHours(hour))
            .ToArray();
        var baselineStarts = Enumerable
            .Range(0, baselineHours)
            .Select(hour => recentFrom - Duration.FromHours(baselineHours - hour))
            .ToArray();
        var fromId = Guid.CreateVersion7();
        var toId = Guid.CreateVersion7();
        var fromActivityId = Guid.CreateVersion7();
        var toActivityId = Guid.CreateVersion7();
        var fromKey = PublicKey(0x11, 0x21);
        var toKey = PublicKey(0x22, 0x32);
        var fromActivityKey = PublicKey(0x71, 0x81);
        var toActivityKey = PublicKey(0x72, 0x82);
        var networkObserverId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(Observer(networkObserverId, PublicKey(0x44, 0x54), now));
        for (var start = baselineFrom; start < end; start += Duration.FromHours(1))
        {
            db.TrafficHours.Add(
                new TrafficHour
                {
                    Start = start,
                    CompletedAt = start + Duration.FromHours(1),
                    LinksCompletedAt = start + Duration.FromHours(1),
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    Totals = "{}",
                }
            );
            db.ObserverTrafficHours.Add(ObserverHour(start, networkObserverId));
        }
        // Only the requested prior hours exist when the history is deliberately
        // sparse; the missing hours leave coverage unknown.
        if (baselineHours < 168)
        {
            db.TrafficHours.RemoveRange(
                db.TrafficHours.Local.Where(hour => hour.Start < baselineStarts[0]).ToArray()
            );
            db.ObserverTrafficHours.RemoveRange(
                db.ObserverTrafficHours.Local.Where(hour => hour.Start < baselineStarts[0])
                    .ToArray()
            );
        }
        db.MeshNodes.Add(DistantNode(fromId, 25.0, 55.0, fromKey));
        db.MeshNodes.Add(DistantNode(toId, 27.0, 55.0, toKey, positioned: targetPosition));
        db.MeshNodes.Add(DistantNode(fromActivityId, 25.1, 55.0, fromActivityKey));
        db.MeshNodes.Add(DistantNode(toActivityId, 26.9, 55.0, toActivityKey));
        await db.SaveChangesAsync(token);
        return new(
            fromId,
            toId,
            networkObserverId,
            fromKey,
            toKey,
            fromActivityId,
            toActivityId,
            fromActivityKey,
            toActivityKey,
            end,
            recentFrom,
            recentStarts,
            baselineStarts
        );
    }

    private static async Task RollDistantCoveredDayAsync(
        TestDatabase database,
        DistantLinkScene scene,
        Instant later,
        int coveredHours,
        CancellationToken token,
        bool fromActivity = true,
        bool toActivity = true
    )
    {
        var end = HistoryRetention.Hour(later);
        var from = end - Duration.FromHours(24);
        await using var db = database.CreateDbContext();
        for (var hour = 0; hour < coveredHours; hour++)
        {
            var start = from + Duration.FromHours(hour);
            db.TrafficHours.Add(
                new TrafficHour
                {
                    Start = start,
                    CompletedAt = start + Duration.FromHours(1),
                    LinksCompletedAt = start + Duration.FromHours(1),
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    Totals = "{}",
                }
            );
            db.ObserverTrafficHours.Add(ObserverHour(start, scene.NetworkObserverId));
            if (fromActivity)
            {
                AddDistantLinkHours(
                    db,
                    [start],
                    LinkEvidenceKind.AdvertFirstHop,
                    scene.FromId,
                    scene.FromActivityId,
                    scene.FromActivityKey[..database.Policy.MinimumBytes]
                );
            }
            if (toActivity)
            {
                AddDistantLinkHours(
                    db,
                    [start],
                    LinkEvidenceKind.ConsecutiveHops,
                    scene.ToId,
                    scene.ToActivityId
                );
            }
        }
        await db.SaveChangesAsync(token);
    }

    private static async Task AddDistantLinkHoursAsync(
        TestDatabase database,
        Instant[] starts,
        LinkEvidenceKind evidence,
        Guid from,
        Guid to,
        CancellationToken token,
        byte[]? firstHop = null
    )
    {
        await using var db = database.CreateDbContext();
        AddDistantLinkHours(db, starts, evidence, from, to, firstHop);
        await db.SaveChangesAsync(token);
    }

    private static void AddDistantLinkHours(
        TrackingDbContext db,
        Instant[] starts,
        LinkEvidenceKind evidence,
        Guid from,
        Guid to,
        byte[]? firstHop = null
    )
    {
        foreach (var start in starts)
        {
            db.LinkTrafficHours.Add(
                new LinkTrafficHour
                {
                    Id = Guid.CreateVersion7(),
                    Start = start,
                    FromNodeId = from,
                    ToNodeId = evidence == LinkEvidenceKind.ConsecutiveHops ? to : null,
                    Evidence = evidence,
                    FirstHopPrefix = evidence == LinkEvidenceKind.AdvertFirstHop ? firstHop : null,
                    FirstAt = start + Duration.FromMinutes(10),
                    LastAt = start + Duration.FromMinutes(20),
                    Receptions = 5,
                }
            );
        }
    }

    private static async Task AddVerifiedAdvertLocationAsync(
        TestDatabase database,
        Guid nodeId,
        double latitude,
        double longitude,
        Instant now,
        CancellationToken token
    )
    {
        var raw = Guid.NewGuid().ToByteArray();
        var hash = SHA256.HashData(raw);
        var contentId = Guid.CreateVersion7();
        var packetId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.PacketContents.Add(
            new StoredPacketContent
            {
                Id = contentId,
                Type = PacketType.Advert,
                Payload = raw,
                PayloadHash = hash,
                PayloadVersion = 1,
                PayloadFacts = new PacketPayloadFactsDto(
                    Advert: new AdvertPayloadFacts(
                        (uint)now.ToUnixTimeSeconds(),
                        "Verified",
                        (int)NodeRole.Repeater,
                        (int)Math.Round(latitude * 1e6),
                        (int)Math.Round(longitude * 1e6)
                    )
                ),
                SignatureVerification = new() { Status = AdvertSignatureStatus.Verified },
            }
        );
        db.MeshPackets.Add(
            new MeshPacket
            {
                Id = packetId,
                ContentId = contentId,
                Type = PacketType.Advert,
                RouteType = RouteType.Flood,
                PacketHash = hash,
                ShortHash = Base64Url.EncodeToString(hash),
                PayloadHash = hash,
                RawPacket = raw,
                PathPrefixWidth = 1,
            }
        );
        await db.SaveChangesAsync(token);
        await db
            .MeshNodes.Where(node => node.Id == nodeId)
            .ExecuteUpdateAsync(
                update => update.SetProperty(node => node.LatestAdvertPacketId, packetId),
                token
            );
    }

    private static MeshNode DistantNode(
        Guid id,
        double longitude,
        double latitude,
        byte[] publicKey,
        bool positioned = true
    ) =>
        new()
        {
            Id = id,
            PublicKey = publicKey,
            SourceType = MeshNodeSourceType.ObservedAdvert,
            Role = NodeRole.Repeater,
            Location = positioned ? DistantPoint(longitude, latitude) : null,
        };

    private static Point DistantPoint(double longitude, double latitude) =>
        new(longitude, latitude) { SRID = 4326 };
}
