using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Nodes;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [Fact]
    public void Route_change_lost_branches_avoid_the_source_and_observer_only_transit()
    {
        var source = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var bridge = Guid.NewGuid();
        var observer = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var reader = new DirectedGraph(
            [
                (source, first),
                (source, second),
                (source, destination),
                (first, source),
                (first, bridge),
                (second, bridge),
                (second, observer),
                (observer, destination),
                (bridge, destination),
            ],
            [source, first, second, bridge]
        ).Reader();
        var token = CancellationToken.None;
        var firstPath = reader.PathAvoiding(first, destination, source, token);
        var secondPath = reader.PathAvoiding(second, destination, source, token);
        Assert.Equal<Guid>([first, bridge, destination], firstPath.GetOrElse([]));
        Assert.Equal<Guid>([second, bridge, destination], secondPath.GetOrElse([]));
        // Changing either the blocked source or the destination needs a different tree.
        Assert.Empty(reader.PathAvoiding(second, destination, bridge, token).GetOrElse([]));
        Assert.Equal<Guid>(
            [first, source],
            reader.PathAvoiding(first, source, bridge, token).GetOrElse([])
        );
    }

    [Fact]
    public void Route_change_route_reader_keeps_a_fallback_that_avoids_the_source()
    {
        var source = Guid.NewGuid();
        var bridge = Guid.NewGuid();
        var middle = Guid.NewGuid();
        var destination = Guid.NewGuid();
        // The canonical shortest path from bridge back to the destination uses the
        // source, but bridge can still fall back through middle.
        var graph = new DirectedGraph(
            [
                (source, bridge),
                (bridge, source),
                (bridge, middle),
                (middle, destination),
                (source, destination),
            ],
            [source, bridge, middle]
        );
        var route = Assert.Single(
            graph
                .Reader()
                .RoutesTo(destination, CancellationToken.None)
                .Where(candidate => candidate.From == source)
        );
        Assert.Equal(1, route.Hops);
        Assert.Equal(2, route.Alternatives);
        Assert.Contains(bridge, route.FirstHops);
        Assert.Contains(destination, route.FirstHops);
    }

    [Fact]
    public void Route_change_route_reader_does_not_count_a_cycle_as_an_alternative()
    {
        var source = Guid.NewGuid();
        var bridge = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var graph = new DirectedGraph(
            [(source, bridge), (bridge, source), (source, destination)],
            [source, bridge]
        );
        var route = Assert.Single(
            graph
                .Reader()
                .RoutesTo(destination, CancellationToken.None)
                .Where(candidate => candidate.From == source)
        );
        Assert.Equal(1, route.Hops);
        Assert.Equal(1, route.Alternatives);
        Assert.Equal(destination, Assert.Single(route.FirstHops));
    }

    [PgmqFact]
    public async Task Route_change_reports_loss_of_observed_connectivity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await RouteChangeRunPrerequisitesAsync(database, now, token);

        await RouteChangeRunAsync(database, now, token);

        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(scene.AId, finding.FromNodeId);
        Assert.Equal(scene.CId, finding.ToNodeId);
        Assert.Equal(scene.BId, finding.BridgeNodeId);
        Assert.Null(finding.CurrentHops);
        Assert.Equal(0, finding.CurrentAlternatives);
        Assert.Equal(2, finding.PreviousHops);
        Assert.Equal(1, finding.PreviousAlternatives);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Equal(scene.RecentFrom, finding.From);
        Assert.Equal(scene.End, finding.To);
        Assert.Equal(scene.BaselineFrom, finding.BaselineFrom);
        Assert.Equal(scene.RecentFrom, finding.BaselineTo);
        Assert.Equal(168, finding.BaselineCoveredHours);
        Assert.Equal(24, finding.RecentCoveredHours);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
    }

    [PgmqFact]
    public async Task Route_change_identifies_a_missing_downstream_bridge_before_an_active_breakpoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        var (first, _) = await RouteChangeAddRelayAsync(database, scene, now, token);
        var baseline = RouteChangePersistentStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, baseline, scene.AId, first);
            RouteChangeAddLinkRows(db, baseline, first, scene.BId);
            RouteChangeAddLinkRows(db, baseline, scene.BId, scene.CId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.AId, first);
            await db.SaveChangesAsync(token);
        }
        await RouteChangeRunPrerequisitesAsync(database, now, token);
        await RouteChangeRunAsync(database, now, token);
        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        Assert.Equal(scene.BId, finding.BridgeNodeId);
        Assert.Equal(3, finding.PreviousHops);
        Assert.Null(finding.CurrentHops);
    }

    [PgmqFact]
    public async Task Route_change_reports_a_longer_detour_and_fewer_alternatives()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token);
        var (dId, eId) = await RouteChangeAddRelayAsync(database, scene, now, token);
        var baseline = RouteChangePersistentStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, baseline, scene.AId, scene.BId);
            RouteChangeAddLinkRows(db, baseline, scene.BId, scene.CId);
            RouteChangeAddLinkRows(db, baseline, scene.AId, dId);
            RouteChangeAddLinkRows(db, baseline, dId, eId);
            RouteChangeAddLinkRows(db, baseline, eId, scene.CId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.AId, dId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, dId, eId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, eId, scene.CId);
            await db.SaveChangesAsync(token);
        }
        await RouteChangeRunPrerequisitesAsync(database, now, token);

        await RouteChangeRunAsync(database, now, token);

        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        // The first hop is still active, but its onward link is gone, so it is the
        // relevant breakpoint on the earlier route.
        Assert.Equal(scene.BId, finding.BridgeNodeId);
        Assert.Equal(2, finding.PreviousHops);
        Assert.Equal(2, finding.PreviousAlternatives);
        Assert.Equal(3, finding.CurrentHops);
        Assert.Equal(1, finding.CurrentAlternatives);
        Assert.False(finding.CoverageUnknown);
    }

    [PgmqFact]
    public async Task Route_change_reports_loss_of_one_of_two_routes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        var (dId, _) = await RouteChangeAddRelayAsync(database, scene, now, token);
        var baseline = RouteChangePersistentStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, baseline, scene.AId, scene.BId);
            RouteChangeAddLinkRows(db, baseline, scene.BId, scene.CId);
            RouteChangeAddLinkRows(db, baseline, scene.AId, dId);
            RouteChangeAddLinkRows(db, baseline, dId, scene.CId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.AId, dId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, dId, scene.CId);
            await db.SaveChangesAsync(token);
        }
        await RouteChangeRunPrerequisitesAsync(database, now, token);

        await RouteChangeRunAsync(database, now, token);

        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        Assert.Equal(scene.BId, finding.BridgeNodeId);
        Assert.Equal(2, finding.PreviousHops);
        Assert.Equal(2, finding.PreviousAlternatives);
        Assert.Equal(2, finding.CurrentHops);
        Assert.Equal(1, finding.CurrentAlternatives);
    }

    [PgmqFact]
    public async Task Route_change_ignores_a_temporary_link()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, RouteChangePersistentStarts(scene), scene.AId, scene.BId);
            RouteChangeAddLinkRows(
                db,
                Enumerable
                    .Range(0, 6)
                    .Select(hour => scene.BaselineFrom + Duration.FromHours(hour))
                    .ToArray(),
                scene.BId,
                scene.CId
            );
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_ignores_an_ended_propagation_link()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            var findingId = Guid.CreateVersion7();
            var propagationId = Guid.CreateVersion7();
            db.DistantLinkFindings.Add(
                new DistantLinkFinding
                {
                    Id = findingId,
                    FromNodeId = scene.BId,
                    ToNodeId = scene.CId,
                    Evidence = LinkEvidenceKind.ConsecutiveHops,
                    Open = true,
                    DetectedAt = scene.BaselineFrom,
                    CheckedAt = now,
                    FirstObserved = scene.BaselineFrom,
                    LastObserved = scene.RecentFrom,
                    Receptions = 5,
                    ActiveHours = 21,
                    PriorCoveredHours = 126,
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    DistanceKm = 120,
                    ThresholdKm = 50,
                    FromLocationSource = "test",
                    ToLocationSource = "test",
                }
            );
            db.PropagationFindings.Add(
                new PropagationFinding
                {
                    Id = propagationId,
                    DetectedAt = scene.BaselineFrom,
                    CheckedAt = scene.RecentFrom,
                    // The event covers the earlier link evidence and has ended. Its
                    // temporary link must not form a route.
                    RecoveredAt = scene.RecentFrom,
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    Members =
                    [
                        new PropagationMember
                        {
                            FindingId = findingId,
                            FirstObserved = scene.BaselineFrom,
                            LastObserved = scene.RecentFrom,
                            ActiveHours = 21,
                            Receptions = 5,
                            FromArea = "from",
                            ToArea = "to",
                        },
                    ],
                }
            );
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_keeps_persistent_evidence_outside_a_propagation_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            var findingId = Guid.CreateVersion7();
            db.DistantLinkFindings.Add(
                new DistantLinkFinding
                {
                    Id = findingId,
                    FromNodeId = scene.BId,
                    ToNodeId = scene.CId,
                    Evidence = LinkEvidenceKind.ConsecutiveHops,
                    Open = true,
                    DetectedAt = scene.BaselineFrom,
                    CheckedAt = scene.BaselineFrom + Duration.FromHours(6),
                    FirstObserved = scene.BaselineFrom,
                    LastObserved = scene.BaselineFrom + Duration.FromHours(6),
                    Receptions = 5,
                    ActiveHours = 6,
                    PriorCoveredHours = 126,
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    DistanceKm = 120,
                    ThresholdKm = 50,
                    FromLocationSource = "test",
                    ToLocationSource = "test",
                }
            );
            db.PropagationFindings.Add(
                new PropagationFinding
                {
                    Id = Guid.CreateVersion7(),
                    DetectedAt = scene.BaselineFrom,
                    CheckedAt = scene.BaselineFrom + Duration.FromHours(6),
                    RecoveredAt = scene.BaselineFrom + Duration.FromHours(6),
                    MinimumHopPrefixBytes = database.Policy.MinimumBytes,
                    Members =
                    [
                        new PropagationMember
                        {
                            FindingId = findingId,
                            FirstObserved = scene.BaselineFrom,
                            LastObserved = scene.BaselineFrom + Duration.FromHours(6),
                            ActiveHours = 6,
                            Receptions = 5,
                            FromArea = "from",
                            ToArea = "to",
                        },
                    ],
                }
            );
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        // Only the six hours inside the event are temporary; the rest of the week
        // still supports the earlier route and its missing bridge.
        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        Assert.Equal(scene.BId, finding.BridgeNodeId);
    }

    [PgmqFact]
    public async Task Route_change_policy_switch_is_not_a_route_loss()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        database.Policy = new(3);

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_ignores_a_moderated_bridge()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = scene.BKey, Excluded = true });
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_never_uses_an_observer_only_transit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bRepeater: false);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, RouteChangePersistentStarts(scene), scene.AId, scene.BId);
            RouteChangeAddLinkRows(db, RouteChangePersistentStarts(scene), scene.BId, scene.CId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.AId, scene.BId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.BId, scene.CId);
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_requires_activity_at_both_route_ends()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(
            database,
            now,
            token,
            bActive: false,
            cActive: false
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        // The quiet end has no recent summary at all.
        await using (var db = database.CreateDbContext())
        {
            await db
                .LinkTrafficHours.Where(row =>
                    row.FromNodeId == scene.CId && row.Start >= scene.RecentFrom
                )
                .ExecuteDeleteAsync(token);
        }

        await RouteChangeRunAsync(database, now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RouteChangeFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Route_change_keeps_opposite_directions_separate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token);
        var baseline = RouteChangePersistentStarts(scene);
        await using (var db = database.CreateDbContext())
        {
            RouteChangeAddLinkRows(db, baseline, scene.AId, scene.BId);
            RouteChangeAddLinkRows(db, baseline, scene.BId, scene.CId);
            RouteChangeAddLinkRows(db, baseline, scene.CId, scene.BId);
            RouteChangeAddLinkRows(db, baseline, scene.BId, scene.AId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.CId, scene.BId);
            RouteChangeAddLinkRows(db, scene.RecentStarts, scene.BId, scene.AId);
            await db.SaveChangesAsync(token);
        }
        await RouteChangeRunPrerequisitesAsync(database, now, token);

        await RouteChangeRunAsync(database, now, token);

        var finding = await RouteChangeSingleAsync(database, scene.AId, scene.CId, token);
        Assert.Equal(scene.BId, finding.BridgeNodeId);
        Assert.Null(finding.CurrentHops);
    }

    [PgmqFact]
    public async Task Route_change_missing_coverage_keeps_an_occurrence_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await RouteChangeRunAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.True(
                (
                    await db.RouteChangeFindings.SingleAsync(
                        finding => finding.FromNodeId == scene.AId && finding.ToNodeId == scene.CId,
                        token
                    )
                ).Open
            );
        }

        // The returning route is real, but eight recent hours can no longer be read.
        await RouteChangeAddLinksAsync(
            database,
            scene.RecentStarts.Skip(8).Take(4).ToArray(),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            scene.RecentStarts.Skip(8).Take(4).ToArray(),
            scene.BId,
            scene.CId,
            token
        );
        await using (var db = database.CreateDbContext())
        {
            db.TrafficPruningHours.AddRange(
                scene.RecentStarts.Take(8).Select(start => new TrafficPruningHour { Start = start })
            );
            await db.SaveChangesAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        var reads = new TrafficReadInterceptor(inspect: command =>
            Assert.DoesNotContain("link_traffic_hours", command.CommandText)
        );
        var detector = new RouteChangeManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(reads)),
            new FixedAssessmentClock(later),
            database.Policy
        );
        await detector.CheckAsync(later, token);
        // A delayed check against the same incomplete window cannot move CheckedAt back.
        await detector.CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RouteChangeFindings.SingleAsync(
            row => row.FromNodeId == scene.AId && row.ToNodeId == scene.CId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Equal(later, finding.CheckedAt);
        Assert.Null(finding.RecoveredAt);
        // The confirmed coverage stays recorded; an unknown check cannot advance it.
        Assert.Equal(24, finding.RecentCoveredHours);
        // The returning route is not healthy evidence while the window is unknown.
        Assert.Null(finding.CurrentHops);
    }

    [PgmqFact]
    public async Task Route_change_recovers_with_affirmative_evidence_preserving_baseline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await ConfirmRouteRecoveryAsync(pruneBaseline: false, timeout.Token);
    }

    [PgmqFact]
    public async Task Route_change_recovers_an_open_pair_even_when_the_baseline_is_incomplete()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await ConfirmRouteRecoveryAsync(pruneBaseline: true, timeout.Token);
    }

    private async Task ConfirmRouteRecoveryAsync(
        bool pruneBaseline,
        CancellationToken cancellationToken
    )
    {
        await using var database = await databases.CreateAsync(cancellationToken);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(
            database,
            now,
            cancellationToken,
            bActive: false
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            cancellationToken
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            cancellationToken
        );
        await RouteChangeRunAsync(database, now, cancellationToken);
        var recoveredAt = now + Duration.FromMinutes(10);
        if (pruneBaseline)
        {
            await using var db = database.CreateDbContext();
            db.TrafficPruningHours.AddRange(
                scene
                    .BaselineStarts.TakeLast(48)
                    .Select(start => new TrafficPruningHour { Start = start })
            );
            await db.SaveChangesAsync(cancellationToken);
        }
        await RouteChangeAddLinksAsync(
            database,
            scene.RecentStarts.Take(4).ToArray(),
            scene.AId,
            scene.BId,
            cancellationToken
        );
        await RouteChangeAddLinksAsync(
            database,
            scene.RecentStarts.Take(4).ToArray(),
            scene.BId,
            scene.CId,
            cancellationToken
        );

        await RouteChangeRunAsync(database, recoveredAt, cancellationToken);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RouteChangeFindings.SingleAsync(
            row => row.FromNodeId == scene.AId && row.ToNodeId == scene.CId,
            cancellationToken
        );
        Assert.Null(finding.Open);
        Assert.Equal(recoveredAt, finding.RecoveredAt);
        Assert.False(finding.CoverageUnknown);
        // The last confirmed loss stays recorded; recovery is its own timestamp.
        Assert.Null(finding.CurrentHops);
        Assert.Equal(0, finding.CurrentAlternatives);
        // The original baseline stays attached to the occurrence it confirmed.
        Assert.Equal(scene.BaselineFrom, finding.BaselineFrom);
        Assert.Equal(2, finding.PreviousHops);
        Assert.Equal(1, finding.PreviousAlternatives);
        Assert.Equal(168, finding.BaselineCoveredHours);
        Assert.Equal(scene.RecentFrom, finding.From);
        Assert.Equal(scene.End, finding.To);
    }

    [PgmqFact]
    public async Task Route_change_recovers_across_an_hour_boundary_without_moving_the_observed_period()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await RouteChangeRunAsync(database, now, token);
        var recoveredAt = now + Duration.FromHours(1);
        // The recovery is detected one hour later, so the first recent hour has
        // already left the window. Seed the returning route and its listeners in
        // hours that remain observable.
        var returning = scene.RecentStarts.Skip(1).Take(4).ToArray();
        await RouteChangeAddLinksAsync(database, returning, scene.AId, scene.BId, token);
        await RouteChangeAddLinksAsync(database, returning, scene.BId, scene.CId, token);
        await using (var db = database.CreateDbContext())
        {
            AddDirectAdvertHours(db, scene.AId, scene.ListenerObserverId, [scene.RecentStarts[1]]);
            AddDirectAdvertHours(db, scene.BId, scene.ListenerObserverId, [scene.RecentStarts[1]]);
            AddDirectAdvertHours(db, scene.CId, scene.ListenerObserverId, [scene.RecentStarts[1]]);
            await db.SaveChangesAsync(token);
        }

        await RouteChangeRunAsync(database, recoveredAt, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RouteChangeFindings.SingleAsync(
            row => row.FromNodeId == scene.AId && row.ToNodeId == scene.CId,
            token
        );
        Assert.Null(finding.Open);
        Assert.Equal(recoveredAt, finding.RecoveredAt);
        Assert.Equal(recoveredAt, finding.CheckedAt);
        // Recovery does not rewrite the period or coverage of the confirmed loss.
        Assert.Equal(scene.RecentFrom, finding.From);
        Assert.Equal(scene.End, finding.To);
        Assert.Equal(24, finding.RecentCoveredHours);
        Assert.Equal(scene.BaselineFrom, finding.BaselineFrom);
        Assert.Equal(scene.RecentFrom, finding.BaselineTo);
        Assert.Null(finding.CurrentHops);
    }

    [PgmqFact]
    public async Task Route_change_observer_outage_keeps_an_occurrence_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await RouteChangeRunAsync(database, now, token);
        await using (var db = database.CreateDbContext())
        {
            await db.ObserverTrafficHours.ExecuteDeleteAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        await RouteChangeRunAsync(database, later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RouteChangeFindings.SingleAsync(
            row => row.FromNodeId == scene.AId && row.ToNodeId == scene.CId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
    }

    // The parent workflow uses this helper to seed one lost route and then runs the
    // real detector itself. It also runs the prerequisite detectors that the Worker
    // runs first, including link decline, which cannot confirm a missing repeater.
    private static async Task<(Guid From, Guid To)> SeedRouteChangeSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var scene = await RouteChangeSeedSceneAsync(database, now, token, bActive: false);
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.AId,
            scene.BId,
            token
        );
        await RouteChangeAddLinksAsync(
            database,
            RouteChangePersistentStarts(scene),
            scene.BId,
            scene.CId,
            token
        );
        await RouteChangeRunPrerequisitesAsync(database, now, token);
        return (scene.AId, scene.CId);
    }

    private static async Task<RouteChangeFinding> RouteChangeSingleAsync(
        TestDatabase database,
        Guid from,
        Guid to,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db.RouteChangeFindings.SingleAsync(
            finding => finding.FromNodeId == from && finding.ToNodeId == to,
            token
        );
    }

    private static Task RouteChangeRunAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    ) =>
        new RouteChangeManager(database, new FixedAssessmentClock(now), database.Policy).CheckAsync(
            now,
            token
        );

    private static async Task RouteChangeRunPrerequisitesAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var clock = new FixedAssessmentClock(now);
        await new LinkDeclineManager(database, clock, database.Policy).CheckAsync(now, token);
        await new PropagationManager(database, clock, database.Policy).CheckAsync(now, token);
    }

    private record RouteChangeScene(
        Guid AId,
        Guid BId,
        Guid CId,
        Guid ListenerNodeId,
        Guid ListenerObserverId,
        Instant End,
        Instant RecentFrom,
        Instant BaselineFrom,
        Instant[] BaselineStarts,
        Instant[] RecentStarts,
        byte[] AKey,
        byte[] BKey,
        byte[] CKey
    );

    private static async Task<RouteChangeScene> RouteChangeSeedSceneAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token,
        bool bActive = true,
        bool bRepeater = true,
        bool cActive = true,
        int bAdvertAgeHours = 1
    )
    {
        var window = HourlyWindow(now);
        var aKey = PublicKey(0x11, 0x21);
        var bKey = PublicKey(0x22, 0x32);
        var cKey = PublicKey(0x33, 0x43);
        var listenerKey = PublicKey(0x66, 0x76);
        var aId = Guid.CreateVersion7();
        var bId = Guid.CreateVersion7();
        var cId = Guid.CreateVersion7();
        var listenerNodeId = Guid.CreateVersion7();
        var listenerObserverId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(Observer(listenerObserverId, listenerKey, now));
        for (var start = window.BaselineFrom; start < window.End; start += Duration.FromHours(1))
        {
            db.TrafficHours.Add(CompletedTrafficHour(start, database.Policy.MinimumBytes));
            db.ObserverTrafficHours.Add(ObserverHour(start, listenerObserverId));
        }
        db.MeshNodes.Add(RouteChangeNode(aId, aKey, NodeRole.Repeater, now, 1));
        // The observer-only case keeps a summary for the non-repeater transit so its
        // observer status is explicit and cannot accidentally make it a repeater.
        if (!bRepeater)
        {
            var bObserverId = Guid.CreateVersion7();
            db.Observers.Add(Observer(bObserverId, bKey, now));
            for (
                var start = window.BaselineFrom;
                start < window.End;
                start += Duration.FromHours(1)
            )
            {
                db.ObserverTrafficHours.Add(ObserverHour(start, bObserverId));
            }
        }
        db.MeshNodes.Add(
            RouteChangeNode(
                bId,
                bKey,
                bRepeater ? NodeRole.Repeater : NodeRole.Client,
                now,
                bAdvertAgeHours
            )
        );
        db.MeshNodes.Add(RouteChangeNode(cId, cKey, NodeRole.Repeater, now, 1));
        db.MeshNodes.Add(RouteChangeNode(listenerNodeId, listenerKey, NodeRole.Repeater, now, 1));
        db.RelayTrafficHours.Add(RelayHour(window.RecentFrom, aId));
        if (bActive)
        {
            db.RelayTrafficHours.Add(RelayHour(window.RecentFrom, bId));
        }
        if (cActive)
        {
            db.RelayTrafficHours.Add(RelayHour(window.RecentFrom, cId));
        }
        // Direct adverts give the listeners that can prove both windows are being
        // observed. B is only heard in the earlier window so a genuinely quiet
        // repeater has no recent summary of any kind.
        AddDirectAdvertHours(db, aId, listenerObserverId, [window.BaselineFrom, window.RecentFrom]);
        AddDirectAdvertHours(db, cId, listenerObserverId, [window.BaselineFrom, window.RecentFrom]);
        AddDirectAdvertHours(db, bId, listenerObserverId, [window.BaselineFrom]);
        await db.SaveChangesAsync(token);
        return new(
            aId,
            bId,
            cId,
            listenerNodeId,
            listenerObserverId,
            window.End,
            window.RecentFrom,
            window.BaselineFrom,
            window.BaselineStarts,
            window.RecentStarts,
            aKey,
            bKey,
            cKey
        );
    }

    private static async Task<(Guid DId, Guid EId)> RouteChangeAddRelayAsync(
        TestDatabase database,
        RouteChangeScene scene,
        Instant now,
        CancellationToken token
    )
    {
        var dId = Guid.CreateVersion7();
        var eId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.MeshNodes.Add(RouteChangeNode(dId, PublicKey(0x44, 0x54), NodeRole.Repeater, now, 1));
        db.MeshNodes.Add(RouteChangeNode(eId, PublicKey(0x55, 0x65), NodeRole.Repeater, now, 1));
        await db.SaveChangesAsync(token);
        return (dId, eId);
    }

    private static Task RouteChangeAddLinksAsync(
        TestDatabase database,
        Instant[] starts,
        Guid from,
        Guid to,
        CancellationToken token
    ) => RouteChangeAddLinkRowsAsync(database, starts, from, to, token);

    private static async Task RouteChangeAddLinkRowsAsync(
        TestDatabase database,
        Instant[] starts,
        Guid from,
        Guid to,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        RouteChangeAddLinkRows(db, starts, from, to);
        await db.SaveChangesAsync(token);
    }

    private static void RouteChangeAddLinkRows(
        TrackingDbContext db,
        Instant[] starts,
        Guid from,
        Guid to
    ) => AddLinkHours(db, starts, LinkEvidenceKind.ConsecutiveHops, from, to);

    private static Instant[] RouteChangePersistentStarts(RouteChangeScene scene) =>
        [
            .. Enumerable
                .Range(0, 7)
                .SelectMany(day =>
                    new[] { 0, 3, 6 }.Select(hour =>
                        scene.BaselineFrom + Duration.FromDays(day) + Duration.FromHours(hour)
                    )
                ),
        ];

    private static MeshNode RouteChangeNode(
        Guid id,
        byte[] publicKey,
        NodeRole role,
        Instant now,
        int advertAgeHours
    ) =>
        new()
        {
            Id = id,
            PublicKey = publicKey,
            SourceType = MeshNodeSourceType.ObservedAdvert,
            Role = role,
            AdvertMetadataTimestamp = (
                now - Duration.FromHours(advertAgeHours)
            ).ToUnixTimeSeconds(),
        };
}
