using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Link_decline_warns_for_a_lost_direction()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        var baseline = PersistentLinkStarts(scene);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            baseline,
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(await db.LinkDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(scene.FromId, finding.FromNodeId);
        Assert.Equal(scene.ToId, finding.ToNodeId);
        Assert.Equal(LinkEvidenceKind.ConsecutiveHops, finding.Evidence);
        Assert.True(finding.Lost);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Equal(scene.RecentFrom, finding.From);
        Assert.Equal(scene.End, finding.To);
        Assert.Equal(scene.BaselineFrom, finding.BaselineFrom);
        Assert.Equal(baseline.Max() + Duration.FromMinutes(20), finding.LastObserved);
        Assert.Equal(0, finding.RecentHours);
        Assert.Equal(baseline.Length, finding.BaselineHours);
        Assert.Equal(24, finding.RecentCoveredHours);
        Assert.Equal(168, finding.BaselineCoveredHours);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
    }

    [PgmqFact]
    public async Task Link_decline_keeps_opposite_directions_separate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        var baseline = PersistentLinkStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            AddLinkDeclineHours(
                db,
                scene,
                baseline,
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            AddLinkDeclineHours(
                db,
                scene,
                baseline,
                LinkEvidenceKind.ConsecutiveHops,
                scene.ToId,
                scene.FromId
            );
            // The reverse direction keeps running for the whole recent day.
            AddLinkDeclineHours(
                db,
                scene,
                scene.RecentStarts,
                LinkEvidenceKind.ConsecutiveHops,
                scene.ToId,
                scene.FromId
            );
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.LinkDeclineFindings.ToArrayAsync(token));
        Assert.Equal(scene.FromId, finding.FromNodeId);
        Assert.Equal(scene.ToId, finding.ToNodeId);
    }

    [PgmqFact]
    public async Task Link_decline_separates_evidence_kinds()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        var baseline = PersistentLinkStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            AddLinkDeclineHours(
                db,
                scene,
                baseline,
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            // The same direction is still heard through a first hop, but the
            // consecutive-hop evidence itself disappears.
            AddLinkDeclineHours(
                db,
                scene,
                scene.RecentStarts,
                LinkEvidenceKind.AdvertFirstHop,
                scene.FromId,
                scene.ToId,
                scene.ToKey[..database.Policy.MinimumBytes]
            );
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.LinkDeclineFindings.ToArrayAsync(token));
        Assert.Equal(scene.FromId, finding.FromNodeId);
        Assert.Equal(scene.ToId, finding.ToNodeId);
        Assert.Equal(LinkEvidenceKind.ConsecutiveHops, finding.Evidence);
    }

    [PgmqFact]
    public async Task Link_decline_declining_activity_is_not_loss()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        var baseline = Enumerable
            .Range(0, 7)
            .SelectMany(day =>
                new[] { 0, 2, 4, 6, 8, 10 }.Select(hour =>
                    scene.BaselineFrom + Duration.FromDays(day) + Duration.FromHours(hour)
                )
            )
            .ToArray();
        var recent = new[] { scene.RecentFrom + Duration.FromHours(1) };
        await using (var db = database.CreateDbContext())
        {
            AddLinkDeclineHours(
                db,
                scene,
                baseline,
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            AddLinkDeclineHours(
                db,
                scene,
                recent,
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.LinkDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.False(finding.Lost);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(1, finding.RecentHours);
        Assert.Equal(baseline.Length, finding.BaselineHours);
    }

    [PgmqFact]
    public async Task Link_decline_temporary_link_does_not_warn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        var temporary = Enumerable
            .Range(0, 6)
            .Select(hour => scene.BaselineFrom + Duration.FromHours(hour))
            .ToArray();
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            temporary,
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.LinkDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Link_decline_recovers_when_activity_returns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.True((await db.LinkDeclineFindings.SingleAsync(token)).Lost);
        }

        var recoveredAt = now + Duration.FromMinutes(10);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            scene.RecentStarts.Take(4).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(recoveredAt))
            .CheckAsync(recoveredAt, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.LinkDeclineFindings.SingleAsync(token);
        Assert.Null(finding.Open);
        Assert.Equal(recoveredAt, finding.RecoveredAt);
        Assert.False(finding.CoverageUnknown);
        Assert.False(finding.Lost);
        Assert.Equal(4, finding.RecentHours);
    }

    [PgmqFact]
    public async Task Link_decline_aged_baseline_recovers_on_returning_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            var confirmed = await db.LinkDeclineFindings.SingleAsync(token);
            Assert.Equal(scene.BaselineFrom, confirmed.BaselineFrom);
            Assert.Equal(21, confirmed.BaselineHours);
            Assert.Equal(168, confirmed.BaselineCoveredHours);
        }

        // The confirmed baseline week is no longer readable. Returning link evidence
        // must recover the occurrence from the preserved baseline instead of leaving it
        // open because the current prior week has aged out.
        await using (var db = database.CreateDbContext())
        {
            await db
                .TrafficHours.Where(hour => hour.Start < scene.RecentFrom)
                .ExecuteDeleteAsync(token);
        }
        var recoveredAt = now + Duration.FromMinutes(10);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            scene.RecentStarts.Take(4).ToArray(),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(recoveredAt))
            .CheckAsync(recoveredAt, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.LinkDeclineFindings.SingleAsync(token);
        Assert.Null(finding.Open);
        Assert.Equal(recoveredAt, finding.RecoveredAt);
        Assert.False(finding.Lost);
        // The current rolling day is always described, while the confirmed baseline
        // start, active hours and covered hours stay together.
        Assert.Equal(scene.RecentFrom, finding.From);
        Assert.Equal(scene.End, finding.To);
        Assert.Equal(4, finding.RecentHours);
        Assert.Equal(scene.BaselineFrom, finding.BaselineFrom);
        Assert.Equal(21, finding.BaselineHours);
        Assert.Equal(168, finding.BaselineCoveredHours);
    }

    [PgmqFact]
    public async Task Link_decline_missing_coverage_stays_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        // Pruned hours can never be rebuilt. More than a quarter of the recent day
        // becomes unknown, which must not close the occurrence.
        await using (var db = database.CreateDbContext())
        {
            db.TrafficPruningHours.AddRange(
                scene.RecentStarts.Take(8).Select(start => new TrafficPruningHour { Start = start })
            );
            await db.SaveChangesAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.LinkDeclineFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        Assert.Equal(16, finding.RecentCoveredHours);
    }

    [PgmqFact]
    public async Task Link_decline_requires_activity_at_both_ends()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(
            database,
            now,
            token,
            activeTo: false,
            toAdvertAgeHours: 60
        );
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        // No recent summary mentions the quiet endpoint at all.
        await using (var db = database.CreateDbContext())
        {
            await db
                .LinkTrafficHours.Where(row =>
                    row.FromNodeId == scene.ToId && row.Start >= scene.RecentFrom
                )
                .ExecuteDeleteAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.LinkDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Link_decline_ignores_moderated_endpoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            db.IdentityPolicies.Add(
                new IdentityPolicy { PublicKey = scene.FromKey, Excluded = true }
            );
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.LinkDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Link_decline_direct_listener_uses_observer_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(
            database,
            now,
            token,
            activeTo: false,
            toAdvertAgeHours: 60
        );
        // The receiver endpoint is only an observer. Fresh summaries prove it was
        // still listening even though its advert lifecycle is long stale.
        var listener = await AddDirectListenerAsync(database, scene, now, true, token);
        await using (var db = database.CreateDbContext())
        {
            AddDirectAdvertHours(db, scene.FromId, listener, PersistentLinkStarts(scene));
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.LinkDeclineFindings.ToArrayAsync(token));
        Assert.Equal(LinkEvidenceKind.DirectAdvert, finding.Evidence);
        Assert.Equal(scene.FromId, finding.FromNodeId);
        Assert.Equal(scene.ToId, finding.ToNodeId);
    }

    [PgmqFact]
    public async Task Link_decline_direct_listener_needs_observer_coverage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(
            database,
            now,
            token,
            activeTo: false,
            toAdvertAgeHours: 60
        );
        // The listener has no summary rows at all. Another unrelated observer must not
        // stand in for it.
        var listener = await AddDirectListenerAsync(database, scene, now, false, token);
        await using (var db = database.CreateDbContext())
        {
            AddDirectAdvertHours(db, scene.FromId, listener, PersistentLinkStarts(scene));
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.LinkDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Link_decline_observer_outage_keeps_an_occurrence_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        // Complete hours remain, but every observer summary disappears. Missing
        // listeners cannot prove a loss or a recovery.
        await using (var db = database.CreateDbContext())
        {
            await db.ObserverTrafficHours.ExecuteDeleteAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.LinkDeclineFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.True(finding.Lost);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Link_decline_rolling_recovery_advances_completed_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var start = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, start, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(start))
            .CheckAsync(start, token);

        // One returning hour is a decline, never a continuing loss.
        var twoHours = start + Duration.FromHours(2);
        await RollLinkDeclineHourAsync(database, scene, start, true, token);
        await RollLinkDeclineHourAsync(
            database,
            scene,
            start + Duration.FromHours(1),
            false,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(twoHours))
            .CheckAsync(twoHours, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.LinkDeclineFindings.SingleAsync(token);
            Assert.True(finding.Open);
            Assert.False(finding.Lost);
            Assert.Equal(1, finding.RecentHours);
        }

        // Two more positive completed hours are enough affirmative evidence.
        var threeHours = start + Duration.FromHours(3);
        await RollLinkDeclineHourAsync(database, scene, start + Duration.FromHours(2), true, token);
        await RollLinkDeclineHourAsync(database, scene, start + Duration.FromHours(3), true, token);
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(threeHours))
            .CheckAsync(threeHours, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.LinkDeclineFindings.SingleAsync(token);
            Assert.Null(finding.Open);
            Assert.Equal(threeHours, finding.RecoveredAt);
            Assert.False(finding.Lost);
        }

        // Continuing activity never reopens the recovered occurrence.
        var fiveHours = start + Duration.FromHours(5);
        await RollLinkDeclineHourAsync(database, scene, start + Duration.FromHours(4), true, token);
        await RollLinkDeclineHourAsync(database, scene, start + Duration.FromHours(5), true, token);
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(fiveHours))
            .CheckAsync(fiveHours, token);
        await using var assert = database.CreateDbContext();
        var settled = await assert.LinkDeclineFindings.SingleAsync(token);
        Assert.Null(settled.Open);
        Assert.Equal(threeHours, settled.RecoveredAt);
    }

    [PgmqFact]
    public async Task Link_decline_destination_listener_coverage_crosses_batches()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        // UUIDs generated in the same millisecond do not preserve creation order.
        var ids = Enumerable.Range(0, 303).Select(_ => Guid.CreateVersion7()).Order().ToArray();
        var sourceId = ids[0];
        var fillerIds = ids[1..301];
        var destinationId = ids[301];
        var destinationKey = PublicKey(0x88, 0x98);
        var destinationObserverId = Guid.CreateVersion7();
        var advertiserId = ids[302];
        var otherId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(
                new MeshNode
                {
                    Id = sourceId,
                    PublicKey = PublicKey(0x33, 0x43),
                    SourceType = MeshNodeSourceType.ObservedAdvert,
                    Role = NodeRole.Repeater,
                    AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
                }
            );
            foreach (var filler in fillerIds)
            {
                db.MeshNodes.Add(
                    new MeshNode
                    {
                        Id = filler,
                        PublicKey = PublicKey(0x55, (byte)(filler.GetHashCode() & 0xFF)),
                        SourceType = MeshNodeSourceType.ObservedAdvert,
                        Role = NodeRole.Repeater,
                        AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
                    }
                );
                AddLinkDeclineHours(
                    db,
                    scene,
                    [scene.BaselineFrom],
                    LinkEvidenceKind.ConsecutiveHops,
                    filler,
                    sourceId
                );
            }
            // The destination has no outgoing summary rows of its own. Its listener
            // association can only come from the advertiser's direct evidence.
            db.MeshNodes.Add(
                new MeshNode
                {
                    Id = destinationId,
                    PublicKey = destinationKey,
                    SourceType = MeshNodeSourceType.ObservedAdvert,
                    Role = NodeRole.Repeater,
                    AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
                }
            );
            db.MeshNodes.Add(
                new MeshNode
                {
                    Id = advertiserId,
                    PublicKey = PublicKey(0x99, 0xA9),
                    SourceType = MeshNodeSourceType.ObservedAdvert,
                    Role = NodeRole.Repeater,
                    AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
                }
            );
            db.Observers.Add(Observer(destinationObserverId, destinationKey, now));
            foreach (var start in AllLinkStarts(scene))
            {
                db.ObserverTrafficHours.Add(ObserverHour(start, destinationObserverId));
            }
            db.RelayTrafficHours.Add(RelayHour(scene.RecentFrom, sourceId));
            AddLinkDeclineHours(
                db,
                scene,
                PersistentLinkStarts(scene),
                LinkEvidenceKind.ConsecutiveHops,
                sourceId,
                destinationId
            );
            AddDirectAdvertHours(
                db,
                advertiserId,
                destinationObserverId,
                [scene.BaselineFrom, scene.RecentFrom]
            );
            // An out-of-page destination can also be the sender rather than the
            // listener. Use a separate listener not present in the source batch.
            db.MeshNodes.Add(
                new MeshNode
                {
                    Id = otherId,
                    PublicKey = PublicKey(0x77, 0x87),
                    Role = NodeRole.Repeater,
                    SourceType = MeshNodeSourceType.ObservedAdvert,
                }
            );
            var listener = Guid.CreateVersion7();
            var listenerKey = PublicKey(0x66, 0x76);
            db.MeshNodes.Add(new MeshNode { Id = Guid.CreateVersion7(), PublicKey = listenerKey });
            db.Observers.Add(Observer(listener, listenerKey, now));
            foreach (var start in AllLinkStarts(scene))
            {
                db.ObserverTrafficHours.Add(ObserverHour(start, listener));
            }
            AddDirectAdvertHours(db, otherId, listener, [scene.BaselineFrom, scene.RecentFrom]);
            AddLinkDeclineHours(
                db,
                scene,
                PersistentLinkStarts(scene),
                LinkEvidenceKind.ConsecutiveHops,
                sourceId,
                otherId
            );
            await db.SaveChangesAsync(token);
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var findings = await assert.LinkDeclineFindings.ToArrayAsync(token);
        Assert.Equal(2, findings.Length);
        Assert.Equal([destinationId, otherId], findings.Select(f => f.ToNodeId).Order().ToArray());
        Assert.All(findings, finding =>
        {
            Assert.Equal(sourceId, finding.FromNodeId);
            Assert.False(finding.CoverageUnknown);
        });
    }

    [PgmqFact]
    public async Task Link_decline_policy_switch_preserves_the_old_occurrence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var switched = now + Duration.FromMinutes(10);
        database.Policy = new(3);
        await using (var db = database.CreateDbContext())
        {
            await db.TrafficHours.ExecuteUpdateAsync(
                update => update.SetProperty(hour => hour.MinimumHopPrefixBytes, 3),
                token
            );
        }
        await NewLinkDeclineDetector(database, new FixedAssessmentClock(switched))
            .CheckAsync(switched, token);

        await using var assert = database.CreateDbContext();
        var findings = await assert
            .LinkDeclineFindings.OrderBy(finding => finding.MinimumHopPrefixBytes)
            .ToArrayAsync(token);
        Assert.Equal(2, findings.Length);
        // The old occurrence keeps its policy and is not refreshed by the new check.
        Assert.Equal(2, findings[0].MinimumHopPrefixBytes);
        Assert.Equal(now, findings[0].CheckedAt);
        Assert.Equal(3, findings[1].MinimumHopPrefixBytes);
        Assert.Equal(switched, findings[1].CheckedAt);
    }

    [PgmqFact]
    public async Task Link_decline_policy_change_is_not_a_radio_failure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        // The baseline was summarised with a different prefix policy, so it cannot be
        // compared with the current hours.
        await using (var db = database.CreateDbContext())
        {
            await db
                .TrafficHours.Where(hour => hour.Start < scene.RecentFrom)
                .ExecuteUpdateAsync(
                    update =>
                        update.SetProperty(
                            hour => hour.MinimumHopPrefixBytes,
                            database.Policy.MinimumBytes + 1
                        ),
                    token
                );
        }

        await NewLinkDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.LinkDeclineFindings.ToArrayAsync(token));
    }

    // The parent workflow uses this helper to seed one lost direction and then runs
    // the real detector itself.
    private static async Task<(Guid From, Guid To)> SeedLinkDeclineSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var scene = await SeedLinkDeclineSceneAsync(database, now, token);
        await AddLinkDeclineHoursAsync(
            database,
            scene,
            PersistentLinkStarts(scene),
            LinkEvidenceKind.ConsecutiveHops,
            scene.FromId,
            scene.ToId,
            token
        );
        return (scene.FromId, scene.ToId);
    }

    private static LinkDeclineManager NewLinkDeclineDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy? policy = null
    ) => new(database, clock, policy ?? database.Policy);

    private record LinkDeclineScene(
        Guid FromId,
        Guid ToId,
        Guid NetworkObserverId,
        byte[] FromKey,
        byte[] ToKey,
        Instant End,
        Instant RecentFrom,
        Instant BaselineFrom,
        Instant[] RecentStarts
    );

    private const string ObserverTotals = "{\"Receptions\":5,\"NonAdvertPayloads\":1}";

    private static async Task<LinkDeclineScene> SeedLinkDeclineSceneAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token,
        bool activeFrom = true,
        bool activeTo = true,
        int toAdvertAgeHours = 1
    )
    {
        var end = HistoryRetention.Hour(now);
        var recentFrom = end - Duration.FromHours(24);
        var baselineFrom = recentFrom - Duration.FromHours(168);
        var recentStarts = Enumerable
            .Range(0, 24)
            .Select(hour => recentFrom + Duration.FromHours(hour))
            .ToArray();
        var fromKey = PublicKey(0x11, 0x21);
        var toKey = PublicKey(0x22, 0x32);
        var listenerKey = PublicKey(0x66, 0x76);
        var fromId = Guid.CreateVersion7();
        var toId = Guid.CreateVersion7();
        var listenerNodeId = Guid.CreateVersion7();
        var networkObserverId = Guid.CreateVersion7();
        var listenerObserverId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(Observer(networkObserverId, PublicKey(0x44, 0x54), now));
        db.Observers.Add(Observer(listenerObserverId, listenerKey, now));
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
            db.ObserverTrafficHours.Add(ObserverHour(start, listenerObserverId));
        }
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = fromId,
                PublicKey = fromKey,
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
                AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
            }
        );
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = toId,
                PublicKey = toKey,
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
                AdvertMetadataTimestamp = (
                    now - Duration.FromHours(toAdvertAgeHours)
                ).ToUnixTimeSeconds(),
            }
        );
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = listenerNodeId,
                PublicKey = listenerKey,
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
                AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
            }
        );
        if (activeFrom)
        {
            db.RelayTrafficHours.Add(RelayHour(recentFrom, fromId));
        }
        if (activeTo)
        {
            db.RelayTrafficHours.Add(RelayHour(recentFrom, toId));
        }
        await db.SaveChangesAsync(token);
        // Each endpoint is associated with a listener that has summary rows in both
        // windows. These one-off direct rows never become a persistent direction.
        AddDirectAdvertHours(db, fromId, listenerObserverId, [baselineFrom, recentFrom]);
        AddDirectAdvertHours(db, toId, listenerObserverId, [baselineFrom, recentFrom]);
        await db.SaveChangesAsync(token);
        return new(
            fromId,
            toId,
            networkObserverId,
            fromKey,
            toKey,
            end,
            recentFrom,
            baselineFrom,
            recentStarts
        );
    }

    private static StoredObserver Observer(Guid id, byte[] publicKey, Instant now) =>
        new()
        {
            Id = id,
            PublicKey = publicKey,
            StatusIntervalSeconds = 60,
            LastStatusArrival = now - Duration.FromSeconds(30),
            LastStatusAt = now - Duration.FromSeconds(30),
            OnlineSince = now - Duration.FromHours(1),
        };

    private static Instant[] AllLinkStarts(LinkDeclineScene scene) =>
        [.. Enumerable.Range(0, 192).Select(hour => scene.BaselineFrom + Duration.FromHours(hour))];

    private static async Task<Guid> AddDirectListenerAsync(
        TestDatabase database,
        LinkDeclineScene scene,
        Instant now,
        bool summaries,
        CancellationToken token
    )
    {
        var observerId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(Observer(observerId, scene.ToKey, now));
        if (summaries)
        {
            foreach (var start in AllLinkStarts(scene))
            {
                db.ObserverTrafficHours.Add(ObserverHour(start, observerId));
            }
        }
        await db.SaveChangesAsync(token);
        return observerId;
    }

    private static async Task RollLinkDeclineHourAsync(
        TestDatabase database,
        LinkDeclineScene scene,
        Instant start,
        bool link,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        if (!await db.TrafficHours.AnyAsync(row => row.Start == start, token))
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
            db.ObserverTrafficHours.Add(ObserverHour(start, scene.NetworkObserverId));
        }
        if (link)
        {
            AddLinkDeclineHours(
                db,
                scene,
                [start],
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                scene.ToId
            );
        }
        await db.SaveChangesAsync(token);
    }

    private static ObserverTrafficHour ObserverHour(Instant start, Guid observerId) =>
        new()
        {
            Start = start,
            ObserverId = observerId,
            Totals = ObserverTotals,
        };

    private static RelayTrafficHour RelayHour(Instant start, Guid nodeId) =>
        new()
        {
            Start = start,
            NodeId = nodeId,
            NonAdvertPayloads = 5,
        };

    private static byte[] PublicKey(byte first, byte second) =>
        [first, second, .. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray()[..14]];

    private static Instant[] PersistentLinkStarts(LinkDeclineScene scene) =>
        [
            .. Enumerable
                .Range(0, 7)
                .SelectMany(day =>
                    new[] { 0, 3, 6 }.Select(hour =>
                        scene.BaselineFrom + Duration.FromDays(day) + Duration.FromHours(hour)
                    )
                ),
        ];

    private static async Task AddLinkDeclineHoursAsync(
        TestDatabase database,
        LinkDeclineScene scene,
        Instant[] starts,
        LinkEvidenceKind evidence,
        Guid from,
        Guid to,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        AddLinkDeclineHours(
            db,
            scene,
            starts,
            evidence,
            from,
            to,
            evidence == LinkEvidenceKind.AdvertFirstHop ? scene.ToKey : null
        );
        await db.SaveChangesAsync(token);
    }

    private static void AddDirectAdvertHours(
        TrackingDbContext db,
        Guid from,
        Guid listenerId,
        Instant[] starts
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
                    Evidence = LinkEvidenceKind.DirectAdvert,
                    ListenerId = listenerId,
                    FirstAt = start + Duration.FromMinutes(5),
                    LastAt = start + Duration.FromMinutes(6),
                    Receptions = 2,
                }
            );
        }
    }

    private static void AddLinkDeclineHours(
        TrackingDbContext db,
        LinkDeclineScene scene,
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
}
