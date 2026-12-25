using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Routing_loop_warns_after_real_compaction_and_refreshes_the_same_occurrence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var repeater = await SeedRoutingLoopSmokeAsync(database, now, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(24);

        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.RoutingLoopFindings.ToArrayAsync(token));
            Assert.Equal(repeater, finding.NodeId);
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(now, finding.DetectedAt);
            Assert.Equal(now, finding.CheckedAt);
            Assert.Equal(from, finding.From);
            Assert.Equal(end, finding.To);
            // Three loop payloads in three receptions; the two clean paths through
            // the repeater are the denominator but never an affected reception.
            Assert.Equal(3, finding.AffectedReceptions);
            Assert.Equal(5, finding.EligibleReceptions);
            Assert.Equal(3, finding.DistinctPayloads);
            Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
            Assert.False(finding.CoverageUnknown);
            Assert.Equal(3, finding.ExampleIds.Length);
            var examples = await db
                .ResolvedHops.Where(hop => finding.ExampleIds.Contains(hop.ReceptionId))
                .ToArrayAsync(token);
            Assert.All(finding.ExampleIds, id =>
                Assert.Contains(examples, hop => hop.ReceptionId == id)
            );
        }

        // A repeated check updates the same occurrence instead of opening another,
        // and reads only the compacted summaries: no projection rescan.
        var later = now + Duration.FromMinutes(10);
        var commands = new TrafficReadInterceptor(inspect: command =>
            Assert.DoesNotContain("resolved_hops", command.CommandText)
        );
        await new RoutingLoopManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(commands)),
            new FixedAssessmentClock(later),
            database.Policy
        ).CheckAsync(later, token);
        await using var assert = database.CreateDbContext();
        var refreshed = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.True(refreshed.Open);
        Assert.Equal(now, refreshed.DetectedAt);
        Assert.Equal(later, refreshed.CheckedAt);
        Assert.Equal(3, refreshed.AffectedReceptions);
        Assert.Equal(5, refreshed.EligibleReceptions);
    }

    [PgmqFact]
    public async Task Routing_loop_requires_three_distinct_payloads_not_duplicate_hearings()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var middle = await AddRoutingLoopNodeAsync(database, scene, token);
        var content = await RoutingLoopContentAsync(database, token);
        await using (var db = database.CreateDbContext())
        {
            // Three observers hearing one transmission are one payload, not three.
            for (var index = 0; index < 3; index++)
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(1 + index),
                    content,
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(scene.RepeaterId)
                );
            }
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        await RoutingLoopCompactAsync(database, scene.HourStart, now, token);

        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.Empty(await db.RoutingLoopFindings.ToArrayAsync(token));
            var summary = await db.RoutingLoopHours.SingleAsync(
                row => row.NodeId == scene.RepeaterId,
                token
            );
            Assert.Equal(3, summary.AffectedReceptions);
            Assert.Single(summary.PayloadIds);
        }

        // Two more distinct payloads reach the repeated-example threshold.
        await using (var db = database.CreateDbContext())
        {
            foreach (var minute in new[] { 10, 11 })
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(minute),
                    await RoutingLoopContentAsync(database, token),
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(scene.RepeaterId)
                );
            }
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        await RoutingLoopCompactAsync(database, scene.HourStart, now, token);
        var later = now + Duration.FromMinutes(10);
        await RoutingLoopDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Equal(5, finding.AffectedReceptions);
        Assert.Equal(5, finding.EligibleReceptions);
        Assert.Equal(3, finding.DistinctPayloads);
        Assert.Equal(3, finding.ExampleIds.Length);
    }

    [PgmqFact]
    public async Task Routing_loop_never_joins_across_a_gap_or_collided_prefix()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var middle = await AddRoutingLoopNodeAsync(database, scene, token);
        var collisionA = await AddRoutingLoopNodeAsync(database, scene, token);
        var collisionB = await AddRoutingLoopNodeAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            // Position one is unresolved: no strong hop exists there, so the two
            // visible selections cannot be proven to be one forwarding chain.
            for (var index = 0; index < 3; index++)
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(1 + index),
                    await RoutingLoopContentAsync(database, token),
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Unresolved(),
                    RoutingLoopHop.Selected(scene.RepeaterId)
                );
            }
            // A prefix collision resolves to several candidates, so position one has
            // no strong selection and the chain must break there too.
            AddRoutingLoopReception(
                db,
                scene,
                scene.HourStart + Duration.FromMinutes(10),
                await RoutingLoopContentAsync(database, token),
                RoutingLoopHop.Selected(scene.RepeaterId),
                RoutingLoopHop.Ambiguous(collisionA, collisionB),
                RoutingLoopHop.Selected(scene.RepeaterId)
            );
            // Two different nodes selected behind the same-looking prefix are an
            // ordinary path, not a loop.
            AddRoutingLoopReception(
                db,
                scene,
                scene.HourStart + Duration.FromMinutes(11),
                await RoutingLoopContentAsync(database, token),
                RoutingLoopHop.Selected(scene.RepeaterId),
                RoutingLoopHop.Selected(middle)
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        await RoutingLoopCompactAsync(database, scene.HourStart, now, token);

        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RoutingLoopHours.ToArrayAsync(token));
        Assert.Empty(await assert.RoutingLoopFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Routing_loop_corrected_selections_recover_the_stale_warning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var repeater = await SeedRoutingLoopHourAsync(database, scene, now, token);
        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);
        var middle = await AddRoutingLoopMiddleAsync(database, scene, token);
        var third = await AddRoutingLoopNodeAsync(database, scene, token);

        // Correct the saved selections: the repeater is now selected once per path,
        // and the projection is rebuilt through the normal correction path.
        await using (var db = database.CreateDbContext())
        {
            var loops = await RoutingLoopAffectedReceptionsAsync(db, repeater, token);
            await RoutingLoopReplaceAssessmentsAsync(
                db,
                scene,
                loops,
                [
                    RoutingLoopHop.Selected(repeater),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(third),
                ],
                token
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        var later = now + Duration.FromMinutes(10);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, scene.HourStart, later, token)
        );
        await using (var db = database.CreateDbContext())
        {
            Assert.Empty(await db.RoutingLoopHours.ToArrayAsync(token));
        }

        await RoutingLoopDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        // Closing preserves the confirmed period, counts and examples for history.
        Assert.Equal(3, finding.AffectedReceptions);
        Assert.Equal(5, finding.EligibleReceptions);
        Assert.Equal(3, finding.DistinctPayloads);
        Assert.Equal(3, finding.ExampleIds.Length);
        Assert.Equal(HistoryRetention.Hour(now) - Duration.FromHours(24), finding.From);
        Assert.False(finding.CoverageUnknown);
    }

    [PgmqFact]
    public async Task Routing_loop_aged_examples_without_current_evidence_keep_the_warning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var repeater = await SeedRoutingLoopHourAsync(database, scene, now, token);
        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        // More than a day later the loop hour has left the comparison window. A new
        // populated hour exists, but it credits other nodes, so the repeater has no
        // evidence inside the window. Its aged-out examples must not prove recovery.
        var aged = now + Duration.FromHours(25);
        var latest = HistoryRetention.Hour(aged) - Duration.FromHours(1);
        var third = await AddRoutingLoopNodeAsync(database, scene, token);
        var middle = await AddRoutingLoopMiddleAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            AddRoutingLoopReception(
                db,
                scene,
                latest + Duration.FromMinutes(5),
                await RoutingLoopContentAsync(database, token),
                RoutingLoopHop.Selected(middle),
                RoutingLoopHop.Selected(third)
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, latest, aged, token)
        );

        await RoutingLoopDetector(database, new FixedAssessmentClock(aged)).CheckAsync(aged, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(aged, finding.CheckedAt);
        // The populated window is fully readable; only recovery evidence is missing.
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(3, finding.AffectedReceptions);
        Assert.Equal(5, finding.EligibleReceptions);
        Assert.Equal(3, finding.DistinctPayloads);
        Assert.Equal(3, finding.ExampleIds.Length);
    }

    [PgmqFact]
    public async Task Routing_loop_coverage_loss_keeps_the_warning_until_the_hour_is_complete()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var repeater = await SeedRoutingLoopHourAsync(database, scene, now, token);
        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);
        var middle = await AddRoutingLoopMiddleAsync(database, scene, token);
        var third = await AddRoutingLoopNodeAsync(database, scene, token);

        // Correct the loop away and add a later populated hour that is not yet
        // compacted. The correction is affirmative, but coverage is not complete.
        var lateStart = scene.HourStart - Duration.FromHours(5);
        await using (var db = database.CreateDbContext())
        {
            var loops = await RoutingLoopAffectedReceptionsAsync(db, repeater, token);
            await RoutingLoopReplaceAssessmentsAsync(
                db,
                scene,
                loops,
                [
                    RoutingLoopHop.Selected(repeater),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(third),
                ],
                token
            );
            AddRoutingLoopReception(
                db,
                scene,
                lateStart + Duration.FromMinutes(5),
                await RoutingLoopContentAsync(database, token),
                RoutingLoopHop.Selected(middle),
                RoutingLoopHop.Selected(repeater)
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        var later = now + Duration.FromMinutes(10);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, scene.HourStart, later, token)
        );
        await RoutingLoopDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.RoutingLoopFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(later, finding.CheckedAt);
            // Missing coverage keeps the last confirmed evidence, not zero.
            Assert.Equal(3, finding.AffectedReceptions);
            Assert.Equal(5, finding.EligibleReceptions);
        }

        var completedAt = later + Duration.FromMinutes(10);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, lateStart, completedAt, token)
        );
        await RoutingLoopDetector(database, new FixedAssessmentClock(completedAt))
            .CheckAsync(completedAt, token);

        await using var assert = database.CreateDbContext();
        var recovered = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.Null(recovered.Open);
        Assert.Equal(completedAt, recovered.RecoveredAt);
        Assert.False(recovered.CoverageUnknown);
        Assert.Equal(3, recovered.AffectedReceptions);
    }

    [PgmqFact]
    public async Task Routing_loop_pruned_and_other_policy_hours_never_confirm_recovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var repeater = await SeedRoutingLoopHourAsync(database, scene, now, token);
        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);
        var middle = await AddRoutingLoopMiddleAsync(database, scene, token);
        var third = await AddRoutingLoopNodeAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            var loops = await RoutingLoopAffectedReceptionsAsync(db, repeater, token);
            await RoutingLoopReplaceAssessmentsAsync(
                db,
                scene,
                loops,
                [
                    RoutingLoopHop.Selected(repeater),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(third),
                ],
                token
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        var later = now + Duration.FromMinutes(10);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, scene.HourStart, later, token)
        );
        await using (var db = database.CreateDbContext())
        {
            db.TrafficPruningHours.Add(
                new TrafficPruningHour { Start = scene.HourStart - Duration.FromHours(5) }
            );
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.RoutingLoopFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
        }

        // A check under another prefix policy must neither use these summaries nor
        // touch the finding that belongs to the active policy.
        var other = new HopPrefixPolicy(database.Policy.MinimumBytes == 3 ? 2 : 3);
        var otherAt = later + Duration.FromMinutes(10);
        await new RoutingLoopManager(database, new FixedAssessmentClock(otherAt), other).CheckAsync(
            otherAt,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.RoutingLoopFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.Equal(later, finding.CheckedAt);
            Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
            Assert.True(finding.CoverageUnknown);
        }
    }

    [PgmqFact]
    public async Task Routing_loop_caps_payload_examples_at_three_per_hour_and_finding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var middle = await AddRoutingLoopNodeAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            for (var index = 0; index < 5; index++)
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(1 + index),
                    await RoutingLoopContentAsync(database, token),
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(scene.RepeaterId)
                );
            }
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        await RoutingLoopCompactAsync(database, scene.HourStart, now, token);

        await using (var db = database.CreateDbContext())
        {
            var summary = await db.RoutingLoopHours.SingleAsync(
                row => row.NodeId == scene.RepeaterId,
                token
            );
            Assert.Equal(5, summary.AffectedReceptions);
            Assert.Equal(3, summary.PayloadIds.Length);
            Assert.Equal(3, summary.ExampleIds.Length);
        }

        await RoutingLoopDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.RoutingLoopFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Equal(5, finding.AffectedReceptions);
        Assert.Equal(3, finding.DistinctPayloads);
        Assert.Equal(3, finding.ExampleIds.Length);
    }

    // One recurring loop repeater with clean paths mixed into the denominator,
    // projected and compacted through the real hourly path. A caller only runs the
    // detector and inspects the occurrence it opens.
    private static async Task<Guid> SeedRoutingLoopSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        return await SeedRoutingLoopHourAsync(database, scene, now, token);
    }

    // Three distinct loop payloads plus two clean paths through the repeater.
    private static async Task<Guid> SeedRoutingLoopHourAsync(
        TestDatabase database,
        RoutingLoopScene scene,
        Instant now,
        CancellationToken token
    )
    {
        var middle = await AddRoutingLoopMiddleAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            for (var minute = 1; minute <= 3; minute++)
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(minute),
                    await RoutingLoopContentAsync(database, token),
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Selected(middle),
                    RoutingLoopHop.Selected(scene.RepeaterId)
                );
            }
            for (var minute = 4; minute <= 5; minute++)
            {
                AddRoutingLoopReception(
                    db,
                    scene,
                    scene.HourStart + Duration.FromMinutes(minute),
                    await RoutingLoopContentAsync(database, token),
                    RoutingLoopHop.Selected(scene.RepeaterId),
                    RoutingLoopHop.Selected(middle)
                );
            }
            await db.SaveChangesAsync(token);
        }
        await RoutingLoopRebuildAsync(database, token);
        Assert.Equal(
            Outcome.Completed,
            await RoutingLoopCompactAsync(database, scene.HourStart, now, token)
        );
        await using var assert = database.CreateDbContext();
        var summary = await assert.RoutingLoopHours.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.Equal(3, summary.AffectedReceptions);
        Assert.Equal(3, summary.PayloadIds.Length);
        return scene.RepeaterId;
    }

    private class RoutingLoopScene
    {
        public required Guid RepeaterId { get; init; }
        public required Guid ObserverId { get; init; }
        public required Guid BrokerId { get; init; }
        public required Instant HourStart { get; init; }
        public Guid? MiddleId { get; set; }
        public Dictionary<Guid, string> Keys { get; } = [];
    }

    private static async Task<RoutingLoopScene> SeedRoutingLoopSceneAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        await SeedRegionAsync(database, token);
        var scene = new RoutingLoopScene
        {
            RepeaterId = Guid.CreateVersion7(),
            ObserverId = Guid.CreateVersion7(),
            BrokerId = Guid.CreateVersion7(),
            HourStart = HistoryRetention.Hour(now) - Duration.FromHours(1),
        };
        await using var db = database.CreateDbContext();
        db.Brokers.Add(
            new StoredBroker
            {
                Id = scene.BrokerId,
                Name = "routing-loop",
                Endpoint = $"ws://routing-loop-{Guid.NewGuid():N}.invalid/mqtt",
                ModifiedAt = now,
            }
        );
        db.Observers.Add(
            new StoredObserver
            {
                Id = scene.ObserverId,
                PublicKey = RandomNumberGenerator.GetBytes(32),
                StatusIntervalSeconds = 60,
                LastStatusArrival = now - Duration.FromSeconds(30),
                LastStatusAt = now - Duration.FromSeconds(30),
                OnlineSince = now - Duration.FromHours(1),
            }
        );
        await db.SaveChangesAsync(token);
        RoutingLoopNode(db, scene, scene.RepeaterId);
        await db.SaveChangesAsync(token);
        return scene;
    }

    private static async Task<Guid> AddRoutingLoopNodeAsync(
        TestDatabase database,
        RoutingLoopScene scene,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var id = RoutingLoopNode(db, scene, null);
        await db.SaveChangesAsync(token);
        return id;
    }

    // The smoke hour uses one stable intermediate node, shared by every path.
    private static async Task<Guid> AddRoutingLoopMiddleAsync(
        TestDatabase database,
        RoutingLoopScene scene,
        CancellationToken token
    )
    {
        if (scene.MiddleId is { } existing)
        {
            return existing;
        }
        var middle = await AddRoutingLoopNodeAsync(database, scene, token);
        scene.MiddleId = middle;
        return middle;
    }

    private static Guid RoutingLoopNode(TrackingDbContext db, RoutingLoopScene scene, Guid? id)
    {
        var nodeId = id ?? Guid.CreateVersion7();
        var key = RandomNumberGenerator.GetBytes(32);
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = nodeId,
                PublicKey = key,
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
            }
        );
        scene.Keys[nodeId] = Convert.ToHexString(key);
        return nodeId;
    }

    private static Task<Outcome> RoutingLoopCompactAsync(
        TestDatabase database,
        Instant start,
        Instant now,
        CancellationToken token
    ) =>
        new TrafficCompactionManager(
            database,
            new HistoryRetention(),
            database.Policy
        ).CompactAsync(new(start, now), token);

    private static async Task RoutingLoopRebuildAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await ResolvedHopProjection.RebuildAsync(db, token);
    }

    private static RoutingLoopManager RoutingLoopDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy? policy = null
    ) => new(database, clock, policy ?? database.Policy);

    private static async Task<Guid> RoutingLoopContentAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var raw = Guid.NewGuid().ToByteArray();
        var contentId = Guid.CreateVersion7();
        db.PacketContents.Add(
            new StoredPacketContent
            {
                Id = contentId,
                Type = PacketType.RawCustom,
                Payload = raw,
                PayloadHash = SHA256.HashData(raw),
            }
        );
        await db.SaveChangesAsync(token);
        return contentId;
    }

    // Real packet, saved assessment with strong selections, and no projections: the
    // normal ResolvedHopProjection rebuild owns the hops.
    private static Guid AddRoutingLoopReception(
        TrackingDbContext db,
        RoutingLoopScene scene,
        Instant at,
        Guid contentId,
        params RoutingLoopHop[] hops
    )
    {
        var raw = Guid.NewGuid().ToByteArray();
        var hash = SHA256.HashData(raw);
        var packetId = Guid.CreateVersion7();
        var receptionId = Guid.CreateVersion7();
        var width = (short)hops.Length;
        raw[1] = (byte)width;
        db.MeshPackets.Add(
            new MeshPacket
            {
                Id = packetId,
                ContentId = contentId,
                Type = PacketType.RawCustom,
                RouteType = RouteType.Flood,
                PacketHash = hash,
                ShortHash = Base64Url.EncodeToString(hash),
                PayloadHash = hash,
                RawPacket = raw,
                PathPrefixWidth = width,
                PathPrefixes = [.. Enumerable.Range(0, hops.Length).Select(index => $"p{index}")],
            }
        );
        db.MeshPacketReceptions.Add(
            new MeshPacketReception
            {
                Id = receptionId,
                BrokerId = scene.BrokerId,
                ObserverId = scene.ObserverId,
                RegionCode = "TST",
                PacketId = packetId,
                ArrivedAt = at,
                AdvertRejectionProcessed = true,
                Signal = new() { Rssi = -70, Snr = 8.5 },
            }
        );
        db.ReceptionPathAssessments.Add(
            new ReceptionPathAssessment
            {
                ReceptionId = receptionId,
                AssessedAt = at,
                PolicyVersion = "routing-loop-test",
                Result = RoutingLoopAssessmentJson(scene, hops),
            }
        );
        return receptionId;
    }

    // The affected receptions are those where the node repeats in one path. Clean
    // paths through the same node have their own width and are left untouched.
    private static async Task<Guid[]> RoutingLoopAffectedReceptionsAsync(
        TrackingDbContext db,
        Guid nodeId,
        CancellationToken token
    ) =>
        await db
            .ResolvedHops.Where(hop => hop.NodeId == nodeId)
            .GroupBy(hop => hop.ReceptionId)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArrayAsync(token);

    private static async Task RoutingLoopReplaceAssessmentsAsync(
        TrackingDbContext db,
        RoutingLoopScene scene,
        Guid[] receptionIds,
        RoutingLoopHop[] hops,
        CancellationToken token
    )
    {
        await db
            .ReceptionPathAssessments.Where(assessment =>
                receptionIds.Contains(assessment.ReceptionId)
            )
            .ExecuteDeleteAsync(token);
        foreach (var receptionId in receptionIds)
        {
            db.ReceptionPathAssessments.Add(
                new ReceptionPathAssessment
                {
                    ReceptionId = receptionId,
                    AssessedAt = scene.HourStart,
                    PolicyVersion = "routing-loop-test",
                    Result = RoutingLoopAssessmentJson(scene, hops),
                }
            );
        }
    }

    // A valid stored assessment: every selected hop carries one neighbour credit, so
    // the projection can select it as strong. Unresolved and ambiguous hops remain in
    // the saved result but produce no projection.
    private static string RoutingLoopAssessmentJson(RoutingLoopScene scene, RoutingLoopHop[] hops)
    {
        var keys = new List<string>();
        var identities = new List<RoutingLoopIdentity>();
        var supports = new List<RoutingLoopSupport>();
        var encoded = new List<RoutingLoopSnapshotHop>(hops.Length);
        var keyIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var identityIndexes = new Dictionary<(Guid Id, string Key), int>();

        int Key(string value)
        {
            if (!keyIndexes.TryGetValue(value, out var index))
            {
                index = keys.Count;
                keys.Add(value);
                keyIndexes[value] = index;
            }
            return index;
        }

        int Identity(Guid nodeId, string key)
        {
            if (!identityIndexes.TryGetValue((nodeId, key), out var index))
            {
                index = identities.Count;
                identities.Add(new RoutingLoopIdentity(nodeId, Key(key)));
                identityIndexes[(nodeId, key)] = index;
            }
            return index;
        }

        foreach (var hop in hops)
        {
            if (hop.SelectedNode is { } nodeId)
            {
                var key = scene.Keys[nodeId];
                var identity = Identity(nodeId, key);
                var neighbour = Key($"neighbour-{supports.Count}");
                supports.Add(new RoutingLoopSupport(neighbour, Key(key), 0, 1));
                encoded.Add(
                    new RoutingLoopSnapshotHop(
                        1,
                        true,
                        0,
                        [new RoutingLoopCandidate(identity, [supports.Count - 1], [])]
                    )
                );
                continue;
            }
            if (hop.Candidates.Length == 0)
            {
                encoded.Add(new RoutingLoopSnapshotHop(2, false, null, []));
                continue;
            }
            encoded.Add(
                new RoutingLoopSnapshotHop(
                    3,
                    false,
                    null,
                    [
                        .. hop.Candidates.Select(candidate => new RoutingLoopCandidate(
                            Identity(candidate, scene.Keys[candidate]),
                            [],
                            []
                        )),
                    ]
                )
            );
        }

        return JsonSerializer.Serialize(
            new RoutingLoopSnapshot(
                3,
                1,
                // The saved status reflects the hops: any position that is not a
                // single resolved selection leaves the assessment partial.
                hops.All(hop => hop.SelectedNode is not null)
                    ? 1
                    : 2,
                [.. keys],
                [.. identities],
                [.. supports],
                [.. encoded]
            )
        );
    }

    private record RoutingLoopHop(Guid? SelectedNode, Guid[] Candidates)
    {
        public static RoutingLoopHop Selected(Guid nodeId) => new(nodeId, []);

        public static RoutingLoopHop Ambiguous(params Guid[] candidates) => new(null, candidates);

        public static RoutingLoopHop Unresolved() => new(null, []);
    }

    private record RoutingLoopSnapshot(
        int Format,
        int Kind,
        int Status,
        string[] Keys,
        RoutingLoopIdentity[] Identities,
        RoutingLoopSupport[] Supports,
        RoutingLoopSnapshotHop[] Hops
    );

    private record RoutingLoopIdentity(Guid Id, int Key);

    private record RoutingLoopSupport(int From, int To, int Basis, int Count);

    private record RoutingLoopSnapshotHop(
        int Outcome,
        bool Unique,
        int? Selected,
        RoutingLoopCandidate[] Candidates
    );

    private record RoutingLoopCandidate(int Identity, int[] Incoming, int[] Outgoing);
}
