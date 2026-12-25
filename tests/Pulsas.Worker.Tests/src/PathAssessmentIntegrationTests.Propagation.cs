using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Regions;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Propagation_brief_cluster_records_one_event_with_areas_and_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(
            await db
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
        Assert.Equal(3, finding.Members.Count);
        Assert.Equal(3, PhysicalPairs(finding).Count);
        Assert.All(finding.Members, member => Assert.Equal("Test Area", member.FromArea));
        Assert.Contains(finding.Members, member =>
            member.ToArea == "55.0°N 27.0°E"
            && member.FirstObserved == cluster.Scene.RecentStarts[0] + Duration.FromMinutes(10)
            && member.LastObserved == cluster.Scene.RecentStarts[5] + Duration.FromMinutes(20)
            && member.ActiveHours == 6
            && member.Receptions == 30
        );
        Assert.All(finding.Members, member => Assert.False(member.PositionsChanged));
        Assert.All(finding.Members, member => Assert.False(member.CoverageChanged));
        // The detector reads the distant link observations and never rewrites them.
        var links = await db.DistantLinkFindings.ToArrayAsync(token);
        Assert.Equal(3, links.Length);
        Assert.All(links, link =>
        {
            Assert.True(link.Open);
            Assert.Null(link.RecoveredAt);
            Assert.Equal(6, link.ActiveHours);
            Assert.Equal(30, link.Receptions);
        });
    }

    [PgmqFact]
    public async Task Propagation_one_busy_link_is_not_a_group()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await SeedPropagationLinksAsync(
            database,
            token,
            PropagationLink(
                database,
                scene.FromId,
                scene.ToId,
                now - Duration.FromHours(1),
                now - Duration.FromHours(1),
                now - Duration.FromMinutes(5),
                receptions: 10_000,
                activeHours: 24
            )
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.PropagationFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_links_first_seen_on_different_days_do_not_group()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        var firstSeen = new[]
        {
            now - Duration.FromHours(72),
            now - Duration.FromHours(48),
            now - Duration.FromHours(24),
        };
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                .. targets.Select(
                    (target, index) =>
                        PropagationLink(
                            database,
                            scene.FromId,
                            target,
                            firstSeen[index],
                            firstSeen[index],
                            now - Duration.FromHours(1)
                        )
                ),
            ]
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.PropagationFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_reverse_direction_is_the_same_physical_link()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        var first = now - Duration.FromHours(1);
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                PropagationLink(database, scene.FromId, targets[0], first, first, now),
                PropagationLink(database, targets[0], scene.FromId, first, first, now),
                PropagationLink(database, scene.FromId, targets[1], first, first, now),
            ]
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using (var db = database.CreateDbContext())
        {
            // Two physical links are not enough even though three directions exist.
            Assert.Empty(await db.PropagationFindings.ToArrayAsync(token));
        }

        await SeedPropagationLinksAsync(
            database,
            token,
            PropagationLink(database, scene.FromId, targets[2], first, first, now)
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(
            await assert
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        Assert.Equal(3, finding.Members.Count);
        Assert.Equal(3, PhysicalPairs(finding).Count);
        Assert.Equal(4, await assert.DistantLinkFindings.CountAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_links_without_a_common_anchor_do_not_group()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        var farFrom = Guid.CreateVersion7();
        var farTo = Guid.CreateVersion7();
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(DistantNode(farFrom, 30.0, 55.0, PublicKey(0xA1, 0xB1)));
            db.MeshNodes.Add(DistantNode(farTo, 32.0, 55.0, PublicKey(0xA2, 0xB2)));
            await db.SaveChangesAsync(token);
        }
        var first = now - Duration.FromHours(1);
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                PropagationLink(database, scene.FromId, targets[0], first, first, now),
                PropagationLink(database, scene.FromId, targets[1], first, first, now),
                PropagationLink(database, farFrom, farTo, first, first, now),
            ]
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.PropagationFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_disjoint_far_ends_do_not_group()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var near = Guid.CreateVersion7();
        var middle = Guid.CreateVersion7();
        var far = Guid.CreateVersion7();
        await using (var db = database.CreateDbContext())
        {
            // Three links share the anchor end. One far end is far away, so no single
            // reference link keeps both corresponding ends within the 50 km area.
            db.MeshNodes.Add(DistantNode(near, 27.0, 55.0, PublicKey(0xC1, 0xD1)));
            db.MeshNodes.Add(DistantNode(middle, 27.4, 55.0, PublicKey(0xC2, 0xD2)));
            db.MeshNodes.Add(DistantNode(far, 23.2, 55.0, PublicKey(0xC3, 0xD3)));
            await db.SaveChangesAsync(token);
        }
        var first = now - Duration.FromHours(1);
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                PropagationLink(database, scene.FromId, near, first, first, now),
                PropagationLink(database, scene.FromId, middle, first, first, now),
                PropagationLink(database, scene.FromId, far, first, first, now),
            ]
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.PropagationFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_new_observer_coverage_is_flagged_without_guessing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await SeedPropagationListenerAsync(
            database,
            cluster.Scene.FromId,
            [.. cluster.Scene.BaselineStarts.Take(2), .. cluster.Scene.RecentStarts.Take(2)],
            now,
            token
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db
                .PropagationFindings.Include(row => row.Members)
                .SingleAsync(token);
            // A listener with readable earlier coverage is not a new observer.
            Assert.All(finding.Members, member => Assert.False(member.CoverageChanged));
        }

        await SeedPropagationListenerAsync(
            database,
            cluster.Scene.FromId,
            cluster.Scene.RecentStarts.Take(2).ToArray(),
            now,
            token
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var updated = await assert
            .PropagationFindings.Include(row => row.Members)
            .SingleAsync(token);
        Assert.All(updated.Members, member => Assert.True(member.CoverageChanged));
    }

    [PgmqFact]
    public async Task Propagation_history_unknown_and_restricted_nodes_are_not_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        var unknown = Guid.CreateVersion7();
        var restricted = Guid.CreateVersion7();
        var restrictedKey = PublicKey(0xE2, 0xF2);
        await using (var db = database.CreateDbContext())
        {
            db.MeshNodes.Add(DistantNode(unknown, 26.95, 55.0, PublicKey(0xE1, 0xF1)));
            db.MeshNodes.Add(DistantNode(restricted, 27.05, 55.0, restrictedKey));
            db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = restrictedKey });
            await db.SaveChangesAsync(token);
        }
        var first = now - Duration.FromHours(1);
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                .. targets.Select(target =>
                    PropagationLink(database, scene.FromId, target, first, first, now)
                ),
                PropagationLink(
                    database,
                    scene.FromId,
                    unknown,
                    first,
                    first,
                    now,
                    historyUnknown: true
                ),
                PropagationLink(database, scene.FromId, restricted, first, first, now),
            ]
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(
            await assert
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        // Only the three known, unrestricted links form the event.
        Assert.Equal(3, finding.Members.Count);
        Assert.DoesNotContain(finding.Members, member => member.Finding.ToNodeId == unknown);
        Assert.DoesNotContain(finding.Members, member => member.Finding.ToNodeId == restricted);
        Assert.Equal(5, await assert.DistantLinkFindings.CountAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_event_ends_after_a_covered_day_without_activity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(
            database,
            cluster.Scene,
            later,
            24,
            token,
            fromActivity: false,
            toActivity: false
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = await db.PropagationFindings.SingleAsync(token);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(3, await db.PropagationMembers.CountAsync(token));
    }

    [PgmqFact]
    public async Task Propagation_missing_coverage_does_not_end_the_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(
            database,
            cluster.Scene,
            later,
            23,
            token,
            fromActivity: false,
            toActivity: false
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = await db.PropagationFindings.SingleAsync(token);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Propagation_unpositioned_endpoint_does_not_end_the_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(
            database,
            cluster.Scene,
            later,
            24,
            token,
            fromActivity: false,
            toActivity: false
        );
        await using (var db = database.CreateDbContext())
        {
            // A missing position is unknown coverage, not proof that the link stopped.
            var node = await db.MeshNodes.SingleAsync(row => row.Id == cluster.Scene.ToId, token);
            node.Location = null;
            await db.SaveChangesAsync(token);
        }
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.PropagationFindings.SingleAsync(token);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Propagation_restricted_member_does_not_prevent_group_cessation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(
            database,
            cluster.Scene,
            later,
            24,
            token,
            fromActivity: false,
            toActivity: false
        );
        await using (var db = database.CreateDbContext())
        {
            var restricted = await db.MeshNodes.SingleAsync(
                row => row.Id == cluster.Targets[1],
                token
            );
            db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = restricted.PublicKey });
            await db.SaveChangesAsync(token);
        }
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.PropagationFindings.SingleAsync(token);
        // The restricted member is not visible evidence, so the remaining group's
        // covered cessation still ends the event.
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Propagation_rerun_reuses_the_same_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(
            await db
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(3, await db.PropagationMembers.CountAsync(token));
        Assert.Equal(now, finding.CheckedAt);
        Assert.Null(finding.RecoveredAt);
        // Reusing the event must not duplicate a link for a reverse direction or
        // recount the same memberships.
        Assert.Equal(3, PhysicalPairs(finding).Count);
    }

    [PgmqFact]
    public async Task Propagation_replacement_direction_refreshes_the_member_and_keeps_the_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        var first = now - Duration.FromHours(1);
        await SeedPropagationLinksAsync(
            database,
            token,
            [
                .. targets.Select(target =>
                    PropagationLink(database, scene.FromId, target, first, first, now)
                ),
            ]
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        Guid originalEventId;
        Instant originalFirstObserved;
        await using (var db = database.CreateDbContext())
        {
            var finding = await db
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .SingleAsync(token);
            originalEventId = finding.Id;
            originalFirstObserved = finding
                .Members.Single(member => member.Finding.ToNodeId == targets[0])
                .FirstObserved;
            // The original direction closes and the same physical link returns as a
            // replacement observation in the reverse direction.
            var old = await db.DistantLinkFindings.SingleAsync(
                row => row.FromNodeId == scene.FromId && row.ToNodeId == targets[0],
                token
            );
            old.Open = null;
            old.RecoveredAt = now;
            db.DistantLinkFindings.Add(
                PropagationLink(
                    database,
                    targets[0],
                    scene.FromId,
                    now,
                    now,
                    now + Duration.FromHours(1),
                    receptions: 99,
                    activeHours: 5
                )
            );
            await db.SaveChangesAsync(token);
        }

        var later = now + Duration.FromHours(1);
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var eventRows = await assert
            .PropagationFindings.Include(row => row.Members)
                .ThenInclude(member => member.Finding)
            .ToArrayAsync(token);
        var updated = Assert.Single(eventRows);
        Assert.Equal(originalEventId, updated.Id);
        Assert.Equal(now, updated.DetectedAt);
        var member = updated.Members.Single(row =>
            row.Finding.FromNodeId == targets[0] || row.Finding.ToNodeId == targets[0]
        );
        Assert.Equal(targets[0], member.Finding.FromNodeId);
        Assert.Equal(scene.FromId, member.Finding.ToNodeId);
        Assert.Equal(99, member.Receptions);
        Assert.Equal(originalFirstObserved, member.FirstObserved);
        Assert.Null(updated.RecoveredAt);
    }

    [PgmqFact]
    public async Task Propagation_lost_established_observer_coverage_is_flagged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        // The listener was established in the baseline week and is absent from the
        // current day. That is a coverage loss, not a new observer.
        await SeedPropagationListenerAsync(
            database,
            cluster.Scene.FromId,
            cluster.Scene.BaselineStarts.Take(2).ToArray(),
            now,
            token
        );

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = await db.PropagationFindings.Include(row => row.Members).SingleAsync(token);
        Assert.All(finding.Members, member => Assert.True(member.CoverageChanged));
    }

    [PgmqFact]
    public async Task Propagation_position_change_since_distant_detection_is_flagged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            // Shift every longitude equally. Distances are unchanged but all
            // reported positions moved before the first event membership.
            foreach (
                var node in await db.MeshNodes.Where(n => n.Location != null).ToArrayAsync(token)
            )
            {
                node.Location = DistantPoint(node.Location!.X + 0.05, node.Location.Y);
            }
            await db.SaveChangesAsync(token);
        }

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(
            await assert
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        Assert.Equal(3, finding.Members.Count);
        Assert.All(finding.Members, member => Assert.True(member.PositionsChanged));
    }

    [PgmqFact]
    public async Task Propagation_recurrence_keeps_the_ended_event_and_starts_a_new_one()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var later = now + Duration.FromHours(24);
        await RollDistantCoveredDayAsync(
            database,
            cluster.Scene,
            later,
            24,
            token,
            fromActivity: false,
            toActivity: false
        );
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        var again = later + Duration.FromHours(2);
        Dictionary<Guid, (Instant First, Instant Last)> original;
        await using (var db = database.CreateDbContext())
        {
            original = await db.PropagationMembers.ToDictionaryAsync(
                member => member.FindingId,
                member => (member.FirstObserved, member.LastObserved),
                token
            );
            // A late observation from before the end is not a recurrence, even when it
            // arrives after the event was closed.
            var links = await db.DistantLinkFindings.ToArrayAsync(token);
            foreach (var link in links)
            {
                link.LastObserved = later - Duration.FromHours(1);
                link.CheckedAt = again;
            }
            await db.SaveChangesAsync(token);
        }
        await NewPropagationDetector(database, new FixedAssessmentClock(again))
            .CheckAsync(again, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.Single(await db.PropagationFindings.ToArrayAsync(token));
        }

        var firstSighting = again - Duration.FromMinutes(20);
        var postEndStart = HistoryRetention.Hour(firstSighting);
        await using (var db = database.CreateDbContext())
        {
            // The distant link detector can keep a link open across the quiet period.
            // Its new activity must start a new propagation event without rewriting
            // the ended one. The earliest covered listening time is the real first
            // sighting, not the previous end or the latest observation.
            db.TrafficHours.Add(CompletedTrafficHour(postEndStart, database.Policy.MinimumBytes));
            db.ObserverTrafficHours.Add(
                ObserverHour(postEndStart, cluster.Scene.NetworkObserverId)
            );
            var links = await db.DistantLinkFindings.ToArrayAsync(token);
            var index = 0;
            foreach (var link in links)
            {
                link.LastObserved = again - Duration.FromMinutes(5);
                link.CheckedAt = again;
                link.ActiveHours = 4;
                link.Receptions = 12;
                var kind = index++ switch
                {
                    0 => LinkEvidenceKind.DirectAdvert,
                    1 => LinkEvidenceKind.AdvertFirstHop,
                    _ => LinkEvidenceKind.ConsecutiveHops,
                };
                var key = await db
                    .MeshNodes.Where(n => n.Id == link.ToNodeId)
                    .Select(n => n.PublicKey)
                    .SingleAsync(token);
                Guid? listener = null;
                if (kind == LinkEvidenceKind.DirectAdvert)
                {
                    listener = Guid.CreateVersion7();
                    db.Observers.Add(Observer(listener.Value, key, again));
                }
                db.LinkTrafficHours.Add(
                    new LinkTrafficHour
                    {
                        Id = Guid.CreateVersion7(),
                        Start = postEndStart,
                        FromNodeId = link.FromNodeId,
                        ToNodeId = kind == LinkEvidenceKind.ConsecutiveHops ? link.ToNodeId : null,
                        ListenerId = listener,
                        FirstHopPrefix =
                            kind == LinkEvidenceKind.AdvertFirstHop
                                ? key[..database.Policy.MinimumBytes]
                                : null,
                        Evidence = kind,
                        FirstAt = firstSighting,
                        LastAt = firstSighting + Duration.FromMinutes(1),
                        Receptions = 3,
                    }
                );
            }
            await db.SaveChangesAsync(token);
        }
        await NewPropagationDetector(database, new FixedAssessmentClock(again))
            .CheckAsync(again, token);

        await using var assert = database.CreateDbContext();
        var findings = await assert
            .PropagationFindings.Include(row => row.Members)
                .ThenInclude(member => member.Finding)
            .OrderBy(row => row.DetectedAt)
            .ThenBy(row => row.Id)
            .ToArrayAsync(token);
        Assert.Equal(2, findings.Length);
        Assert.Equal(later, findings[0].RecoveredAt);
        Assert.Equal(now, findings[0].DetectedAt);
        Assert.Null(findings[1].RecoveredAt);
        Assert.Equal(again, findings[1].DetectedAt);
        Assert.Equal(3, original.Count);
        Assert.All(findings, finding =>
            Assert.Equal(
                original.Keys.Order(),
                finding.Members.Select(member => member.FindingId).Order()
            )
        );
        Assert.All(findings[1].Members, member =>
        {
            Assert.Equal(firstSighting, member.FirstObserved);
            Assert.Equal(again - Duration.FromMinutes(5), member.LastObserved);
        });
        Assert.All(findings[0].Members, member =>
        {
            Assert.Equal(original[member.FindingId], (member.FirstObserved, member.LastObserved));
            Assert.True(member.LastObserved < later);
        });
    }

    [PgmqFact]
    public async Task Propagation_changed_position_is_flagged_on_a_later_check()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var cluster = await SeedPropagationClusterAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            var node = await db.MeshNodes.SingleAsync(row => row.Id == cluster.Scene.ToId, token);
            // About three kilometres, well beyond the reporting tolerance.
            node.Location = DistantPoint(27.05, 55.0);
            var links = await db.DistantLinkFindings.ToArrayAsync(token);
            foreach (var link in links)
            {
                link.LastObserved = now + Duration.FromMinutes(30);
                link.CheckedAt = now + Duration.FromMinutes(30);
            }
            await db.SaveChangesAsync(token);
        }

        var later = now + Duration.FromHours(1);
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(
            await assert
                .PropagationFindings.Include(row => row.Members)
                    .ThenInclude(member => member.Finding)
                .ToArrayAsync(token)
        );
        Assert.Equal(3, finding.Members.Count);
        Assert.Contains(finding.Members, member =>
            member.Finding.ToNodeId == cluster.Scene.ToId
            && member.PositionsChanged
            && member.ToLongitude == 27.05
        );
        Assert.All(
            finding.Members.Where(member => member.Finding.ToNodeId != cluster.Scene.ToId),
            member => Assert.False(member.PositionsChanged)
        );
    }

    // The parent workflow calls this helper to seed one propagation cluster and then
    // runs the real detector itself.
    private static async Task SeedPropagationSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        await SeedPropagationClusterAsync(database, now, token);
    }

    private static PropagationManager NewPropagationDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy? policy = null
    ) => new(database, clock, policy ?? database.Policy);

    private record PropagationCluster(DistantLinkScene Scene, Guid[] Targets);

    // The cluster reuses the temporary link scene from PULSAS-168. The real distant
    // link detector records the three links, so this detector only groups known
    // observations.
    private static async Task<PropagationCluster> SeedPropagationClusterAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        await SeedPropagationAreaAsync(database, token);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        var targets = await SeedPropagationTargetsAsync(database, scene, token);
        foreach (var target in targets)
        {
            await AddDistantLinkHoursAsync(
                database,
                scene.RecentStarts.Take(6).ToArray(),
                LinkEvidenceKind.ConsecutiveHops,
                scene.FromId,
                target,
                token
            );
        }
        await NewDistantLinkDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        return new(scene, targets);
    }

    private static async Task<Guid[]> SeedPropagationTargetsAsync(
        TestDatabase database,
        DistantLinkScene scene,
        CancellationToken token
    )
    {
        var second = Guid.CreateVersion7();
        var third = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.MeshNodes.Add(DistantNode(second, 26.9, 55.0, PublicKey(0x93, 0xA3)));
        db.MeshNodes.Add(DistantNode(third, 27.1, 55.0, PublicKey(0x94, 0xA4)));
        await db.SaveChangesAsync(token);
        return [scene.ToId, second, third];
    }

    private static async Task<Guid> SeedPropagationAreaAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        var regionId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Regions.Add(
            new StoredRegion
            {
                Id = regionId,
                Code = "TST",
                Name = "Test Area",
                CountryCode = "LT",
                // Covers the anchor at 25 E, 55 N but not the distant ends.
                Shape = (NetTopologySuite.Geometries.MultiPolygon)
                    new NetTopologySuite.IO.WKTReader().Read(
                        "SRID=4326;MULTIPOLYGON(((24 54,26 54,26 56,24 56,24 54)))"
                    ),
            }
        );
        await db.SaveChangesAsync(token);
        return regionId;
    }

    private static async Task<Guid> SeedPropagationListenerAsync(
        TestDatabase database,
        Guid endpoint,
        Instant[] starts,
        Instant now,
        CancellationToken token
    )
    {
        var observerId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(Observer(observerId, PublicKey(0xB5, 0xC5), now));
        await db.SaveChangesAsync(token);
        AddDirectAdvertHours(db, endpoint, observerId, starts);
        await db.SaveChangesAsync(token);
        return observerId;
    }

    private static DistantLinkFinding PropagationLink(
        TestDatabase database,
        Guid from,
        Guid to,
        Instant detectedAt,
        Instant firstObserved,
        Instant lastObserved,
        long receptions = 10,
        int activeHours = 2,
        bool historyUnknown = false
    ) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            FromNodeId = from,
            ToNodeId = to,
            Evidence = LinkEvidenceKind.ConsecutiveHops,
            Open = true,
            DetectedAt = detectedAt,
            CheckedAt = lastObserved,
            FirstObserved = firstObserved,
            LastObserved = lastObserved,
            Receptions = receptions,
            ActiveHours = activeHours,
            PriorCoveredHours = 168,
            MinimumHopPrefixBytes = database.Policy.MinimumBytes,
            DistanceKm = 120,
            ThresholdKm = 100,
            FromLocationSource = "Stored registry",
            ToLocationSource = "Stored registry",
            HistoryUnknown = historyUnknown,
        };

    private static async Task SeedPropagationLinksAsync(
        TestDatabase database,
        CancellationToken token,
        params DistantLinkFinding[] findings
    )
    {
        await using var db = database.CreateDbContext();
        db.DistantLinkFindings.AddRange(findings);
        await db.SaveChangesAsync(token);
    }

    private static HashSet<(Guid Low, Guid High)> PhysicalPairs(PropagationFinding finding) =>
        [
            .. finding.Members.Select(member =>
                member.Finding.FromNodeId.CompareTo(member.Finding.ToNodeId) <= 0
                    ? (member.Finding.FromNodeId, member.Finding.ToNodeId)
                    : (member.Finding.ToNodeId, member.Finding.FromNodeId)
            ),
        ];
}
