using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Telemetry;
using Pulsas.TrafficGenerator;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_reads_observed_route_changes_without_traversing_the_graph()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var (from, to) = await SeedRouteChangeSmokeAsync(database, now, token);
        var detector = new RouteChangeManager(database, clock, database.Policy);
        await detector.CheckAsync(now, token);
        await detector.CheckAsync(now, token);
        var reads = new TrafficReadInterceptor(inspect: cmd =>
        {
            Assert.DoesNotContain("link_traffic_hours", cmd.CommandText);
            Assert.DoesNotContain("resolved_hops", cmd.CommandText);
        });
        var reader = new ObserverReportReadManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(reads)),
            database.Policy
        );
        var page = await reader.ReadRouteChangesAsync(new(100, default), token);
        Assert.Equal(1, reads.Count);
        var finding = Assert.Single(page, f => f.FromNodeId == from && f.ToNodeId == to);
        Assert.Equal(2, finding.PreviousHops);
        Assert.Null(finding.CurrentHops);
        Assert.NotNull(finding.BridgeNodeId);
        Assert.False(finding.CoverageUnknown);
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await using var gateway = BuildLiveGateway(database, clock: clock);
            await StartLiveGatewayAsync(gateway, token);
            await browser.CheckAsync(gateway.Urls.Single(), "route-change", finding.Id, token);
        }
    }

    [PgmqFact]
    public async Task Network_health_hides_and_deletes_a_moderated_route_change()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var (from, to) = await SeedRouteChangeSmokeAsync(database, now, token);
        var detector = new RouteChangeManager(database, clock, database.Policy);
        await detector.CheckAsync(now, token);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var page = await reader.ReadRouteChangesAsync(new(100, default), token);
        var finding = Assert.Single(page, f => f.FromNodeId == from && f.ToNodeId == to);
        await using var db = database.CreateDbContext();
        var bridge = await db.MeshNodes.SingleAsync(n => n.Id == finding.BridgeNodeId, token);
        db.IdentityPolicies.Add(
            new IdentityPolicy { PublicKey = bridge.PublicKey, Excluded = true }
        );
        await db.SaveChangesAsync(token);
        Assert.DoesNotContain(await reader.ReadRouteChangesAsync(new(100, default), token), f =>
            f.Id == finding.Id
        );
        var key = Convert.ToHexStringLower(bridge.PublicKey);
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.False(await db.RouteChangeFindings.AnyAsync(f => f.Id == finding.Id, token));
    }

    [PgmqFact]
    public async Task Network_health_measures_incremental_route_check_on_a_directed_mesh()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await CheckDirectedMeshRoutesAsync(openBacklog: false, timeout.Token);
    }

    [PgmqFact]
    public async Task Network_health_sustains_an_open_route_backlog_across_repeated_checks()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await CheckDirectedMeshRoutesAsync(openBacklog: true, timeout.Token);
    }

    private async Task CheckDirectedMeshRoutesAsync(
        bool openBacklog,
        CancellationToken cancellationToken
    )
    {
        const int ThirdShortcutStep = 13;
        await using var database = await databases.CreateAsync(cancellationToken);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var scene = await SeedLinkDeclineSceneAsync(database, now, cancellationToken);
        // Sequential identifiers keep every tied shortest path ordered the same way in
        // both graphs, so the reported pairs repeat exactly.
        var nodes = Enumerable.Range(0, 128).Select(MeshNodeId).ToArray();
        await using (var db = database.CreateDbContext())
        {
            var listener = await db
                .Observers.Where(o => o.Id != scene.NetworkObserverId)
                .Select(o => o.Id)
                .SingleAsync(cancellationToken);
            var persistent = PersistentLinkStarts(scene);
            var recent = scene.RecentStarts.Take(6).ToArray();
            for (var i = 0; i < nodes.Length; i++)
            {
                var node = DistantNode(nodes[i], 25, 55, PublicKey(0xab, (byte)i));
                node.AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds();
                db.MeshNodes.Add(node);
                db.RelayTrafficHours.Add(RelayHour(scene.RecentFrom, node.Id));
                AddDirectAdvertHours(db, node.Id, listener, [scene.BaselineFrom, scene.RecentFrom]);
                foreach (var step in new[] { 1, 7 })
                {
                    var target = nodes[(i + step) % nodes.Length];
                    AddLinkHours(db, persistent, LinkEvidenceKind.ConsecutiveHops, node.Id, target);
                    // Lose eight distributed shortcuts but keep the directed ring.
                    if (i % 16 != 0 || step != 7)
                    {
                        AddLinkHours(db, recent, LinkEvidenceKind.ConsecutiveHops, node.Id, target);
                    }
                }
                if (openBacklog && i % 16 == 0)
                {
                    // The third shortcut only ever appears in the baseline week, so the
                    // pair loses two first hops while its endpoints stay active.
                    AddLinkHours(
                        db,
                        persistent,
                        LinkEvidenceKind.ConsecutiveHops,
                        node.Id,
                        nodes[(i + ThirdShortcutStep) % nodes.Length]
                    );
                }
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        await NewLinkDeclineDetector(database, clock).CheckAsync(now, cancellationToken);
        await NewPropagationDetector(database, clock).CheckAsync(now, cancellationToken);
        var reads = new TrafficReadInterceptor(inspect: cmd =>
        {
            Assert.DoesNotContain("resolved_hops", cmd.CommandText);
            Assert.DoesNotContain("reception_path_assessments", cmd.CommandText);
        });
        var detector = new RouteChangeManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(reads)),
            clock,
            database.Policy
        );
        async Task<RouteChangeFinding[]> SnapshotAsync()
        {
            await using var db = database.CreateDbContext();
            return await db
                .RouteChangeFindings.AsNoTracking()
                .OrderBy(finding => finding.Id)
                .ToArrayAsync(cancellationToken);
        }

        static void AssertSameRoutes(RouteChangeFinding[] expected, RouteChangeFinding[] actual)
        {
            Assert.Equal(expected.Length, actual.Length);
            foreach (var (before, after) in expected.Zip(actual))
            {
                Assert.Equivalent(before, after, strict: true);
                Assert.Equal(
                    (before.CheckedAt, before.DetectedAt, before.RecoveredAt),
                    (after.CheckedAt, after.DetectedAt, after.RecoveredAt)
                );
                Assert.Equal(
                    (before.From, before.To, before.BaselineFrom, before.BaselineTo),
                    (after.From, after.To, after.BaselineFrom, after.BaselineTo)
                );
            }
        }

        async Task RunAsync(string label, Instant at)
        {
            var count = reads.Count;
            var allocated = HealthQualificationEnabled ? GC.GetTotalAllocatedBytes(true) : 0;
            var rss = HealthQualificationEnabled ? Environment.WorkingSet : 0;
            var timer = HealthQualificationTimer();
            await detector.CheckAsync(at, cancellationToken);
            if (timer is { } measured)
            {
                output.WriteLine(
                    $"{label} route comparison: {measured.Elapsed.TotalMilliseconds:F1} ms, {reads.Count - count} commands, {GC.GetTotalAllocatedBytes(true) - allocated} process bytes allocated, {Environment.WorkingSet - rss} working-set delta"
                );
            }
        }

        await RunAsync("Initial", now);
        var initial = await SnapshotAsync();
        Assert.All(initial, finding =>
        {
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.False(finding.CoverageUnknown);
        });
        Assert.Equal(openBacklog ? 3976 : 2512, initial.Length);
        if (openBacklog)
        {
            // The third shortcut only exists in the baseline week, so this pair keeps
            // its open occurrence while losing two of its baseline first hops.
            var third = Assert.Single(initial, finding =>
                finding.FromNodeId == nodes[0] && finding.ToNodeId == nodes[ThirdShortcutStep]
            );
            Assert.True(third.PreviousAlternatives - third.CurrentAlternatives >= 2);
        }
        await RunAsync("Warm", now);
        // A repeated check refreshes the backlog without duplicating an occurrence or
        // rewriting one that is still open.
        AssertSameRoutes(initial, await SnapshotAsync());
        await using var check = database.CreateDbContext();
        if (HealthQualificationEnabled)
        {
            output.WriteLine(
                $"Mesh: {await check.LinkTrafficHours.CountAsync(cancellationToken)} link hours, {await check.RouteChangeFindings.CountAsync(cancellationToken)} changes"
            );
        }
        Assert.True(
            await check.RouteChangeFindings.AnyAsync(
                f => f.FromNodeId == nodes[0] && f.ToNodeId == nodes[7] && f.CurrentHops > 1,
                cancellationToken
            )
        );
        var reader = new ObserverReportReadManager(database, database.Policy);
        var first = await reader.ReadRouteChangesAsync(new(20, default), cancellationToken);
        Assert.Equal(20, first.Length);
        var last = first[^1];
        var after = new IObserverReportReadManager.Position(false, last.DetectedAt, last.Id);
        var second = await reader.ReadRouteChangesAsync(
            new(20, Option.Some(after)),
            cancellationToken
        );
        Assert.Equal(20, second.Length);
        Assert.Empty(first.Select(f => f.Id).Intersect(second.Select(f => f.Id)));
        if (!openBacklog)
        {
            return;
        }
        // Model a backlog where only half of the destinations still have open routes.
        var closed = nodes.Take(64).ToHashSet();
        foreach (var row in initial.Where(row => closed.Contains(row.ToNodeId)))
        {
            check.Attach(row);
            row.Open = null;
            row.RecoveredAt = now + Duration.FromMinutes(5);
        }
        Assert.Equal(
            64,
            initial.Where(row => row.Open == true).Select(row => row.ToNodeId).Distinct().Count()
        );
        // Retain persistent baseline edges but too few covered hours for new findings.
        var baselineGone = now + Duration.FromMinutes(10);
        check.TrafficPruningHours.AddRange(
            Enumerable
                .Range(1, 48)
                .Select(hour => new TrafficPruningHour
                {
                    Start = scene.RecentFrom - Duration.FromHours(hour),
                })
        );
        await check.SaveChangesAsync(cancellationToken);
        check.ChangeTracker.Clear();
        await RunAsync("Baseline unreadable", baselineGone);
        // Only the check time advances: the occurrence keeps its identity, confirmed
        // metrics and window because no baseline route was compared.
        foreach (var finding in initial.Where(row => row.Open == true))
        {
            finding.CheckedAt = baselineGone;
        }
        AssertSameRoutes(initial, await SnapshotAsync());

        // Losing the recent summaries marks the same occurrences unknown instead of
        // closing them or moving their last confirmed metrics.
        var recentGone = baselineGone + Duration.FromMinutes(10);
        check.TrafficPruningHours.AddRange(
            scene.RecentStarts.Take(8).Select(start => new TrafficPruningHour { Start = start })
        );
        await check.SaveChangesAsync(cancellationToken);
        await RunAsync("Recent unreadable", recentGone);
        foreach (var finding in initial.Where(row => row.Open == true))
        {
            finding.CheckedAt = recentGone;
            finding.CoverageUnknown = true;
        }
        AssertSameRoutes(initial, await SnapshotAsync());
    }

    private static Guid MeshNodeId(int index) => new(index + 1, 0, 0, new byte[8]);

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_detects_a_collision_in_compacted_saved_assessments()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedRoutingLoopSceneAsync(database, now, token);
        var other = await AddRoutingLoopNodeAsync(database, scene, token);
        var content = await RoutingLoopContentAsync(database, token);
        var starts = new List<Instant>();
        await using var db = database.CreateDbContext();
        for (var day = 0; day < 4; day++)
        {
            for (var hour = 1; hour <= 2; hour++)
            {
                var start = now - Duration.FromDays(day) - Duration.FromHours(hour);
                starts.Add(start);
                for (var i = 0; i < 10; i++)
                {
                    AddRoutingLoopReception(
                        db,
                        scene,
                        start + Duration.FromMinutes(i),
                        content,
                        RoutingLoopHop.Selected(scene.RepeaterId),
                        day == 0
                            ? RoutingLoopHop.Ambiguous(scene.RepeaterId, other)
                            : RoutingLoopHop.Selected(other),
                        day == 0 && i < 4
                            ? RoutingLoopHop.Unresolved()
                            : RoutingLoopHop.Selected(scene.RepeaterId)
                    );
                }
            }
        }
        foreach (var packet in db.MeshPackets.Local)
        {
            packet.PathPrefixes = ["010203", "aabbcc", "010203"];
        }
        await db.SaveChangesAsync(token);
        await RoutingLoopRebuildAsync(database, token);
        foreach (var start in starts)
        {
            await RoutingLoopCompactAsync(database, start, now, token);
        }
        await new ResolutionDeclineManager(
            database,
            new FixedAssessmentClock(now),
            database.Policy
        ).CheckAsync(now, token);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var finding = Assert.Single(
            await reader.ReadResolutionDeclinesAsync(new(2, default), token)
        );
        Assert.Equal(32, finding.Current.Resolved);
        Assert.Equal(20, finding.Current.Ambiguous);
        Assert.Equal(8, finding.Current.Unresolved);
        Assert.Contains("010203", finding.Prefixes);
        Assert.Equal(180, finding.Baseline.Resolved);
        Assert.Equal(3, finding.BaselineDays);
        Assert.Equal("aabbcc", Assert.Single(finding.NewCollisions));
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await using var gateway = BuildLiveGateway(
                database,
                clock: new FixedAssessmentClock(now)
            );
            await StartLiveGatewayAsync(gateway, token);
            await browser.CheckAsync(
                gateway.Urls.Single(),
                "resolution-decline",
                finding.Id,
                token
            );
        }
    }

    [PgmqFact]
    public async Task Network_health_resolution_uses_quality_summaries_and_keeps_confirmed_counts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await SeedResolutionSmokeAsync(database, now, token);
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            Assert.DoesNotContain("resolved_hops", command.CommandText);
            Assert.DoesNotContain("reception_path_assessments", command.CommandText);
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var detector = new ResolutionDeclineManager(factory, clock, database.Policy);
        var timer = HealthQualificationTimer();
        await detector.CheckAsync(now, token);
        LogHealthCheck(timer, "Resolution check", reads.Count);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var finding = Assert.Single(
            await reader.ReadResolutionDeclinesAsync(new(2, default), token)
        );
        Assert.Equal("TST", finding.RegionCode);
        Assert.False(finding.CoverageUnknown);
        Assert.NotEmpty(finding.NewCollisions);
        Assert.All(finding.NewCollisions, p => Assert.Contains(p, finding.Prefixes));
        Assert.Equal(now - Duration.FromHours(2), finding.From);
        Assert.Equal(now, finding.To);
        await using var db = database.CreateDbContext();
        await db
            .ObserverTrafficHours.Where(o => o.Start == finding.From)
            .ExecuteUpdateAsync(set => set.SetProperty(o => o.QualityDetail, (string?)null), token);
        await detector.CheckAsync(now, token);
        var unknown = Assert.Single(
            await reader.ReadResolutionDeclinesAsync(new(2, default), token)
        );
        Assert.Equal(finding.Id, unknown.Id);
        Assert.True(unknown.CoverageUnknown);
        Assert.Null(unknown.RecoveredAt);
        Assert.Equal(finding.Current, unknown.Current);
        Assert.Equal(finding.Baseline, unknown.Baseline);
        var changedPolicy = new ObserverReportReadManager(
            database,
            new(database.Policy.MinimumBytes == 3 ? 2 : 3)
        );
        Assert.Empty(await changedPolicy.ReadResolutionDeclinesAsync(new(2, default), token));
        var stored = await db.ResolutionDeclineFindings.SingleAsync(token);
        stored.Open = null;
        stored.RecoveredAt = now;
        await db.SaveChangesAsync(token);
        Assert.Equal(
            finding.Id,
            Assert
                .Single(await changedPolicy.ReadResolutionDeclinesAsync(new(2, default), token))
                .Id
        );
        var retention = new TrafficCompactionManager(
            database,
            new("1.00:00:00", "2.00:00:00"),
            database.Policy
        );
        await retention.ExpireAsync(new(now + Duration.FromDays(3)), token);
        Assert.Empty(await reader.ReadResolutionDeclinesAsync(new(2, default), token));
    }

    [PgmqFact]
    public async Task Network_health_pruning_removes_loop_detail_without_implying_recovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedRoutingLoopSmokeAsync(database, now, token);
        var detector = new RoutingLoopManager(
            database,
            new FixedAssessmentClock(now),
            database.Policy
        );
        await detector.CheckAsync(now, token);
        var later = now + Duration.FromHours(1);
        var cleaned = await new PacketRetentionManager(database, new("00:20:00")).CleanAsync(
            new(later),
            token
        );
        Assert.True(cleaned.ReceptionsRemoved >= 3);
        await new TrafficCompactionManager(database, new(), database.Policy).BackfillLoopsAsync(
            new(later),
            token
        );
        await detector.CheckAsync(later, token);
        await using var db = database.CreateDbContext();
        Assert.False(await db.RoutingLoopHours.AnyAsync(token));
        var reader = new ObserverReportReadManager(database, database.Policy);
        var finding = Assert.Single(await reader.ReadRoutingLoopsAsync(new(2, default), token));
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Empty(finding.Examples);
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_backfills_loop_hours_once_and_only_reads_retained_examples()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var nodeId = await SeedRoutingLoopSmokeAsync(database, now, token);
        await using var db = database.CreateDbContext();
        var expected = await db
            .RoutingLoopHours.Where(h => h.NodeId == nodeId)
            .SumAsync(h => h.AffectedReceptions, token);
        Assert.True(expected >= 3);
        await db.RoutingLoopHours.ExecuteDeleteAsync(token);
        await db.TrafficHours.ExecuteUpdateAsync(
            set => set.SetProperty(h => h.LoopsCompletedAt, (Instant?)null),
            token
        );
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        await compaction.BackfillLoopsAsync(new(now), token);
        Assert.Equal(
            expected,
            await db
                .RoutingLoopHours.Where(h => h.NodeId == nodeId)
                .SumAsync(h => h.AffectedReceptions, token)
        );
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            Assert.DoesNotContain("resolved_hops", command.CommandText);
            Assert.DoesNotContain("reception_path_assessments", command.CommandText);
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        await new TrafficCompactionManager(factory, new(), database.Policy).BackfillLoopsAsync(
            new(now),
            token
        );
        var detector = new RoutingLoopManager(factory, clock, database.Policy);
        var timer = HealthQualificationTimer();
        await detector.CheckAsync(now, token);
        LogHealthCheck(timer, "Routing loop check (including backfill discovery)", reads.Count);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var loop = Assert.Single(await reader.ReadRoutingLoopsAsync(new(2, default), token));
        Assert.Equal(nodeId, loop.NodeId);
        Assert.Equal(expected, loop.AffectedReceptions);
        Assert.Equal(3, loop.DistinctPayloads);
        Assert.False(loop.CoverageUnknown);
        Assert.All(loop.Examples, example =>
        {
            Assert.Equal(nodeId, example.Hops[0].NodeId);
            Assert.Equal(nodeId, example.Hops[^1].NodeId);
            Assert.True(example.Hops.Length >= 2);
        });
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await using var gateway = BuildLiveGateway(database, clock: clock);
            await StartLiveGatewayAsync(gateway, token);
            await browser.CheckAsync(gateway.Urls.Single(), "routing-loop", nodeId, token);
        }
        var other = loop.Examples.SelectMany(e => e.Hops).First(h => h.NodeId != nodeId).NodeId;
        var key = await db
            .MeshNodes.Where(n => n.Id == other)
            .Select(n => n.PublicKey)
            .SingleAsync(token);
        db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = key, Excluded = true });
        await db.SaveChangesAsync(token);
        var hidden = Assert.Single(await reader.ReadRoutingLoopsAsync(new(2, default), token));
        Assert.DoesNotContain(hidden.Examples.SelectMany(e => e.Hops), h => h.NodeId == other);
        Assert.True(hidden.CoverageUnknown);
        var subject = await db.MeshNodes.SingleAsync(n => n.Id == nodeId, token);
        subject.Role = null;
        await db.SaveChangesAsync(token);
        Assert.Empty(await reader.ReadRoutingLoopsAsync(new(2, default), token));
        subject.Role = NodeRole.Repeater;
        db.Observers.Add(Observer(Guid.CreateVersion7(), subject.PublicKey, now));
        await db.SaveChangesAsync(token);
        Assert.Empty(await reader.ReadRoutingLoopsAsync(new(2, default), token));
    }

    [PgmqFact]
    public async Task Network_health_deleting_a_participant_releases_the_two_remaining_links()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedPropagationSmokeAsync(database, now, token);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using var db = database.CreateDbContext();
        Assert.Equal(3, await db.PropagationMembers.CountAsync(token));
        var target = await db
            .DistantLinkFindings.OrderBy(f => f.Id)
            .Select(f => f.ToNodeId)
            .FirstAsync(token);
        var key = Convert.ToHexStringLower(
            await db
                .MeshNodes.Where(n => n.Id == target)
                .Select(n => n.PublicKey)
                .SingleAsync(token)
        );
        var preview = (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[
            1
        ][..64];
        await AdminAsync(database, 0, ["delete", key, "--confirm", preview], token);
        Assert.False(await db.PropagationFindings.AnyAsync(token));
        Assert.False(await db.PropagationMembers.AnyAsync(token));
        Assert.Equal(2, await db.DistantLinkFindings.CountAsync(token));
    }

    [PgmqFact]
    public async Task Network_health_deleting_a_shared_endpoint_removes_the_empty_event()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedPropagationSmokeAsync(database, now, token);
        await using var db = database.CreateDbContext();
        var source = await db
            .DistantLinkFindings.Select(f => f.FromNodeId)
            .Distinct()
            .SingleAsync(token);
        var key = Convert.ToHexStringLower(
            await db
                .MeshNodes.Where(n => n.Id == source)
                .Select(n => n.PublicKey)
                .SingleAsync(token)
        );
        async Task<string> Preview() =>
            (await AdminAsync(database, 0, ["delete", key], token)).Split("Preview = ")[1][..64];
        var stale = await Preview();
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        Assert.True(await db.PropagationFindings.AnyAsync(token));
        await AdminAsync(database, 2, ["delete", key, "--confirm", stale], token);
        await AdminAsync(database, 0, ["delete", key, "--confirm", await Preview()], token);
        Assert.False(await db.PropagationFindings.AnyAsync(token));
        Assert.False(await db.PropagationMembers.AnyAsync(token));
        Assert.False(await db.DistantLinkFindings.AnyAsync(token));
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_groups_visible_distant_links_without_changing_originals()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await SeedPropagationSmokeAsync(database, now, token);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var originals = await reader.ReadDistantLinksAsync(new(100, default), token);
        var reads = new TrafficReadInterceptor();
        var detector = new PropagationManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(reads)),
            clock,
            database.Policy
        );
        var timer = HealthQualificationTimer();
        await detector.CheckAsync(now, token);
        LogHealthCheck(timer, "Propagation check", reads.Count);
        var group = Assert.Single(await reader.ReadPropagationAsync(new(2, default), token));
        await detector.CheckAsync(now, token);
        Assert.Equal(
            group.Id,
            Assert.Single(await reader.ReadPropagationAsync(new(2, default), token)).Id
        );
        Assert.Equal(
            originals.ToArray(),
            (await reader.ReadDistantLinksAsync(new(100, default), token)).ToArray()
        );
        Assert.True(group.Links.Length >= 3);
        Assert.NotEmpty(group.FromArea);
        Assert.NotEmpty(group.ToArea);
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ propagationFindings(first: 1) { edges { node { id links { id } } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("propagationFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.Equal(group.Id, node.GetProperty("id").GetGuid());
        Assert.Equal(group.Links.Length, node.GetProperty("links").GetArrayLength());
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(gateway.Urls.Single(), "propagation", group.Id, token);
        }
        await using var db = database.CreateDbContext();
        var sources = group.Links.Select(l => l.FromNodeId).Distinct().ToArray();
        foreach (
            var key in await db
                .MeshNodes.Where(n => sources.Contains(n.Id))
                .Select(n => n.PublicKey)
                .ToArrayAsync(token)
        )
        {
            db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = key, Excluded = true });
        }
        await db.SaveChangesAsync(token);
        Assert.Empty(await reader.ReadPropagationAsync(new(2, default), token));
        var stored = await db.PropagationFindings.SingleAsync(token);
        stored.RecoveredAt = now;
        await db.SaveChangesAsync(token);
        var retention = new TrafficCompactionManager(
            database,
            new("1.00:00:00", "2.00:00:00"),
            database.Policy
        );
        await retention.ExpireAsync(new(now + Duration.FromDays(3)), token);
        Assert.False(await db.PropagationFindings.AnyAsync(token));
        Assert.False(await db.PropagationMembers.AnyAsync(token));
        Assert.Equal(originals.Length, await db.DistantLinkFindings.CountAsync(token));
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_night_timeline_only_shows_supplied_device_metrics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var id = await SeedNightGapSmokeAsync(database, now, token);
        var reads = new TrafficReadInterceptor();
        var detector = new NightGapManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(reads)),
            clock,
            database.Policy
        );
        var timer = HealthQualificationTimer();
        await detector.CheckAsync(now, token);
        LogHealthCheck(timer, "Night gap check", reads.Count);
        var reader = new ObserverReportReadManager(database, database.Policy);
        var finding = Assert.Single(await reader.ReadNightGapsAsync(new(2, default), token));
        Assert.Equal(id, finding.NodeId);
        Assert.InRange(finding.AffectedNights, 3, finding.CoveredNights);
        Assert.Equal(finding.AffectedNights, finding.Periods.Length);
        Assert.All(finding.Periods, p =>
        {
            Assert.Null(p.BatteryVoltage);
            Assert.Null(p.SupplyVoltage);
            Assert.Null(p.UptimeResetAt);
            Assert.True(p.ReturnedAt > p.SilentFrom);
        });
        var night = finding.Periods[0];
        var returned = night.ReturnedAt;
        await using var db = database.CreateDbContext();
        void Sample(DeviceMetric metric, decimal value, Instant at) =>
            db.DeviceMeasurements.Add(
                new DeviceMeasurement
                {
                    Id = Guid.CreateVersion7(),
                    NodeId = id,
                    Source = MeasurementSource.ObserverStatus,
                    Metric = metric,
                    Value = value,
                    SampledAt = at,
                    ArrivedAt = at,
                }
            );
        Sample(DeviceMetric.Uptime, 90000, night.SilentFrom - Duration.FromMinutes(5));
        Sample(DeviceMetric.Uptime, 60, returned);
        Sample(DeviceMetric.BatteryVoltage, 3.72m, returned);
        await db.SaveChangesAsync(token);
        var telemetry = new TelemetryCompactionManager(database, new());
        await telemetry.MaintainAsync(new(id, new(now, false)), token);
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ nightGapFindings(first: 1) { edges { node { nodeId periods { batteryVoltage supplyVoltage uptimeResetAt } } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("nightGapFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.Equal(id, node.GetProperty("nodeId").GetGuid());
        var period = node.GetProperty("periods")[0];
        Assert.Equal(3.72, period.GetProperty("batteryVoltage").GetDouble());
        Assert.Equal(JsonValueKind.Null, period.GetProperty("supplyVoltage").ValueKind);
        Assert.Equal(
            returned.ToDateTimeOffset(),
            period.GetProperty("uptimeResetAt").GetDateTimeOffset()
        );
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(gateway.Urls.Single(), "night-gap", id, token);
        }
        // A corrected sample invalidates the compacted hour until it is rebuilt.
        Sample(DeviceMetric.BatteryVoltage, 3.8m, returned + Duration.FromMinutes(1));
        await db.SaveChangesAsync(token);
        var pending = Assert.Single(await reader.ReadNightGapsAsync(new(2, default), token));
        Assert.Null(pending.Periods[0].BatteryVoltage);
        await telemetry.MaintainAsync(new(id, new(now, false)), token);
        var corrected = Assert.Single(await reader.ReadNightGapsAsync(new(2, default), token));
        Assert.Equal(3.8, corrected.Periods[0].BatteryVoltage);
        var key = await db
            .MeshNodes.Where(n => n.Id == id)
            .Select(n => n.PublicKey)
            .SingleAsync(token);
        db.IdentityPolicies.Add(new IdentityPolicy { PublicKey = key, Excluded = true });
        await db.SaveChangesAsync(token);
        Assert.Empty(await reader.ReadNightGapsAsync(new(2, default), token));
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_shows_a_distant_link_as_an_observation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var (source, target) = await SeedDistantLinkSmokeAsync(database, now, token);
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            Assert.DoesNotContain("resolved_hops", command.CommandText);
            Assert.DoesNotContain("neighbour_observations", command.CommandText);
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var manager = new DistantLinkManager(factory, clock, database.Policy);
        var timer = HealthQualificationTimer();
        await manager.CheckAsync(now, token);
        LogHealthCheck(timer, "Distant link check", reads.Count);
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ distantLinkFindings(first: 1) { edges { node { fromNodeId toNodeId distanceKm thresholdKm historyUnknown activeHours receptions priorCoveredHours fromLocationSource toLocationSource } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("distantLinkFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.Equal(source, node.GetProperty("fromNodeId").GetGuid());
        Assert.Equal(target, node.GetProperty("toNodeId").GetGuid());
        Assert.False(node.GetProperty("historyUnknown").GetBoolean());
        Assert.True(
            node.GetProperty("distanceKm").GetDouble()
                >= node.GetProperty("thresholdKm").GetDouble()
        );
        Assert.True(node.GetProperty("priorCoveredHours").GetInt32() >= 126);
        Assert.Equal(6, node.GetProperty("activeHours").GetInt32());
        Assert.Equal(30, node.GetProperty("receptions").GetInt64());
        Assert.InRange(node.GetProperty("distanceKm").GetDouble(), 127, 128);
        Assert.NotEmpty(node.GetProperty("fromLocationSource").GetString()!);
        Assert.NotEmpty(node.GetProperty("toLocationSource").GetString()!);
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(gateway.Urls.Single(), "distant-link", source, token);
        }
        await using var db = database.CreateDbContext();
        var origin = await db.MeshNodes.SingleAsync(n => n.Id == source, token);
        db.IdentityPolicies.Add(
            new IdentityPolicy { PublicKey = origin.PublicKey, Excluded = true }
        );
        await db.SaveChangesAsync(token);
        var reader = new ObserverReportReadManager(database, database.Policy);
        Assert.Empty(await reader.ReadDistantLinksAsync(new(2, default), token));
        db.MeshNodes.Remove(origin);
        await db.SaveChangesAsync(token);
        Assert.False(await db.DistantLinkFindings.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Network_health_pages_distant_sources_without_recounting_link_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedDistantLinkSceneAsync(database, now, token);
        await using (var seed = database.CreateDbContext())
        {
            for (var i = 0; i < 260; i++)
            {
                var id = Guid.CreateVersion7();
                seed.MeshNodes.Add(DistantNode(id, 25, 55, PublicKey(0xab, (byte)i)));
                AddLinkHours(
                    seed,
                    scene.RecentStarts,
                    LinkEvidenceKind.ConsecutiveHops,
                    id,
                    scene.ToId
                );
            }
            await seed.SaveChangesAsync(token);
        }
        var sawPagedCandidates = false;
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            // Candidate sources are keyed and paged, so an inspection never loads the
            // whole link catalogue or pages it by hand.
            if (
                command.CommandText.Contains("link_traffic_hours", StringComparison.Ordinal)
                && command.CommandText.Contains("UNION", StringComparison.Ordinal)
            )
            {
                Assert.Contains("LIMIT", command.CommandText);
                sawPagedCandidates = true;
            }
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var manager = new DistantLinkManager(
            factory,
            new FixedAssessmentClock(now),
            database.Policy
        );
        var timer = HealthQualificationTimer();
        await manager.CheckAsync(now, token);
        Assert.True(
            sawPagedCandidates,
            "The source catalogue should be read as a paged union of current and open sources."
        );
        LogHealthCheck(timer, "Distant link batch (260 sources, 6240 hours)", reads.Count);
        await manager.CheckAsync(now, token);
        await using var db = database.CreateDbContext();
        Assert.Equal(260, await db.DistantLinkFindings.CountAsync(token));
        Assert.False(
            await db.DistantLinkFindings.AnyAsync(
                f => f.ActiveHours != 24 || f.Receptions != 120,
                token
            )
        );
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_reads_directed_loss_from_hourly_summaries_only()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var (source, target) = await SeedLinkDeclineSmokeAsync(database, now, token);
        var summaries = false;
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            summaries |= command.CommandText.Contains(
                "link_traffic_hours",
                StringComparison.Ordinal
            );
            Assert.DoesNotContain("resolved_hops", command.CommandText);
            Assert.DoesNotContain("neighbour_observations", command.CommandText);
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var manager = new LinkDeclineManager(factory, clock, database.Policy);
        var timer = HealthQualificationTimer();
        await manager.CheckAsync(now, token);
        LogHealthCheck(timer, "Link decline check", reads.Count);
        Assert.True(summaries);
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ linkDeclineFindings(first: 1) { edges { node { fromNodeId toNodeId lost coverageUnknown recentHours baselineHours from to baselineFrom } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("linkDeclineFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.Equal(source, node.GetProperty("fromNodeId").GetGuid());
        Assert.Equal(target, node.GetProperty("toNodeId").GetGuid());
        Assert.True(node.GetProperty("lost").GetBoolean());
        Assert.False(node.GetProperty("coverageUnknown").GetBoolean());
        Assert.Equal(0, node.GetProperty("recentHours").GetInt32());
        Assert.True(node.GetProperty("baselineHours").GetInt32() > 0);
        var from = node.GetProperty("from").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromDays(1), node.GetProperty("to").GetDateTimeOffset() - from);
        Assert.Equal(
            TimeSpan.FromDays(7),
            from - node.GetProperty("baselineFrom").GetDateTimeOffset()
        );
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(gateway.Urls.Single(), "link-decline", source, token);
        }
        // A restriction on the destination must hide the whole direction, not
        // merely its display name. Deleting either endpoint owns its history.
        await using var db = database.CreateDbContext();
        var otherPolicy = new ObserverReportReadManager(
            database,
            new(database.Policy.MinimumBytes == 1 ? 2 : 1)
        );
        Assert.Empty(await otherPolicy.ReadLinksAsync(new(2, default), token));
        var destination = await db.MeshNodes.SingleAsync(n => n.Id == target, token);
        db.IdentityPolicies.Add(
            new IdentityPolicy { PublicKey = destination.PublicKey, Excluded = true }
        );
        await db.SaveChangesAsync(token);
        var reader = new ObserverReportReadManager(database, database.Policy);
        Assert.Empty(await reader.ReadLinksAsync(new(2, default), token));
        db.MeshNodes.Remove(destination);
        await db.SaveChangesAsync(token);
        Assert.False(await db.LinkDeclineFindings.AnyAsync(token));
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_shows_forwarding_decline_for_an_advertising_repeater()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await SeedForwardingDeclineEvidenceAsync(database, observer, relay, now, token);
        var timer = HealthQualificationTimer();
        await ForwardingDeclineDetector(database, clock).CheckAsync(now, token);
        LogHealthCheck(timer, "Forwarding decline check");
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ forwardingDeclineFindings(first: 1) { edges { node { nodeId forwarded expectedForwarded insufficientEvidence } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("forwardingDeclineFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.False(node.GetProperty("insufficientEvidence").GetBoolean());
        Assert.Equal(0, node.GetProperty("forwarded").GetInt64());
        Assert.Equal(16, node.GetProperty("expectedForwarded").GetInt64());
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(
                gateway.Urls.Single(),
                "forwarding-decline",
                node.GetProperty("nodeId").GetGuid(),
                token
            );
        }
    }

    [PgmqFact]
    public async Task Network_health_forwarding_decline_keeps_concurrent_recompaction_consistent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await SeedForwardingDeclineEvidenceAsync(database, observer, relay, now, token);
        await ForwardingDeclineDetector(database, clock).CheckAsync(now, token);
        // A late packet is accepted while a detector is reading the compacted totals.
        // The raw regional count and the older forwarding total must not be combined.
        var readingTotals = false;
        var injected = false;
        var reads = new TrafficReadInterceptor(inspect: command =>
            readingTotals = command.CommandText.Contains(
                "relay_traffic_hours",
                StringComparison.Ordinal
            )
        );
        reads.BeforeRead = async (_, cancellationToken) =>
        {
            if (!readingTotals || injected)
            {
                return;
            }
            injected = true;
            await ReceiveAndProcessAsync(
                database,
                observer,
                ForwardedFlood(relay),
                (now - Duration.FromMinutes(5)).ToDateTimeOffset(),
                cancellationToken
            );
            // Recompact with the original timestamp. CompletedAt alone cannot tell
            // the two versions apart.
            await CompactReceptionHourAsync(
                database,
                now - Duration.FromHours(1),
                now,
                cancellationToken
            );
        };
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        await new ForwardingDeclineManager(
            factory,
            clock,
            NodeLifecycleConfiguration.Read(_ => null),
            database.Policy,
            new()
        ).CheckAsync(now, token);
        Assert.True(injected);
        await using var db = database.CreateDbContext();
        var snapshot = await db.ForwardingDeclineFindings.SingleAsync(token);
        Assert.Equal(0, snapshot.Forwarded);
        Assert.Equal(16, snapshot.RegionalTraffic);
        await ForwardingDeclineDetector(database, clock).CheckAsync(now, token);
        await db.Entry(snapshot).ReloadAsync(token);
        Assert.Equal(1, snapshot.Forwarded);
        Assert.Equal(17, snapshot.RegionalTraffic);
        Assert.Null(snapshot.RecoveredAt);
    }

    // Four real days of adverts, forwarding and clean floods, each compacted through
    // the hourly path, then the reporter status the detector needs. Callers only run
    // the detector and inspect the finding they are exercising.
    private static async Task SeedForwardingDeclineEvidenceAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        AdvertSigningKey relay,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        for (var day = 3; day >= 0; day--)
        {
            var start = now - Duration.FromDays(day) - Duration.FromHours(2);
            var at = start.ToDateTimeOffset();
            await ReceiveAndProcessAsync(
                database,
                observer,
                SignedAdvert(relay, at),
                at,
                cancellationToken
            );
            foreach (var hour in new[] { 0, 1 })
            {
                var period = start + Duration.FromHours(hour);
                for (var i = 0; i < 8; i++)
                {
                    var payload = new byte[] { (byte)day, (byte)hour, (byte)i };
                    var packet =
                        day == 0
                            ? PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, payload)
                            : PacketCodec.Create(
                                RouteType.Flood,
                                PacketType.RawCustom,
                                payload,
                                relay.PublicKey.AsSpan(..2),
                                2
                            );
                    await ReceiveAndProcessAsync(
                        database,
                        observer,
                        PacketCodec.Encode(packet),
                        (period + Duration.FromMinutes(i + 1)).ToDateTimeOffset(),
                        cancellationToken
                    );
                }
                await CompactReceptionHourAsync(database, period, now, cancellationToken);
            }
        }
        await SeedReceptionStatusAsync(
            database,
            observer,
            now + Duration.FromSeconds(45),
            null,
            cancellationToken
        );
    }

    [PgmqFact]
    public async Task Network_health_checks_repeater_batches_without_skipping_nodes()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var at = (now - Duration.FromDays(3)).ToDateTimeOffset();
        const int count = 260;
        for (var index = 0; index < count; index++)
        {
            using var repeater = AdvertSigningKey.Generate();
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(repeater, at), at, token);
        }
        await SeedReceptionStatusAsync(
            database,
            observer,
            now + Duration.FromSeconds(45),
            null,
            token
        );
        var sawPagedCatalogue = false;
        var reads = new TrafficReadInterceptor(inspect: command =>
        {
            // The catalogue is paged by key, so one batch never reads every repeater.
            if (
                command.CommandText.Contains("FROM node_information", StringComparison.Ordinal)
                && command.CommandText.Contains("AdvertMetadataTimestamp", StringComparison.Ordinal)
            )
            {
                Assert.Contains("LIMIT", command.CommandText);
                sawPagedCatalogue = true;
            }
        });
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var manager = new RepeaterActivityManager(
            factory,
            new FixedAssessmentClock(now),
            NodeLifecycleConfiguration.Read(_ => null),
            database.Policy,
            new()
        );
        var timer = HealthQualificationTimer();
        await manager.CheckAsync(now, token);
        Assert.True(sawPagedCatalogue, "The repeater catalogue should be read as a paged query.");
        LogHealthCheck(timer, $"Repeater batch ({count} nodes)", reads.Count);
        await using var db = database.CreateDbContext();
        Assert.Equal(
            count,
            await db.RepeaterActivityFindings.CountAsync(
                f => f.Open == true && !f.CoverageUnknown,
                token
            )
        );
        Assert.True(reads.Count < count, "The detector should not query each repeater separately.");
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_exposes_verified_repeater_activity_and_coverage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        foreach (var days in new[] { 5, 4, 3 })
        {
            var at = (now - Duration.FromDays(days)).ToDateTimeOffset();
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(repeater, at), at, token);
        }
        await SeedReceptionStatusAsync(
            database,
            observer,
            now + Duration.FromSeconds(45),
            null,
            token
        );
        var manager = RepeaterActivityDetector(database, clock);
        var timer = HealthQualificationTimer();
        await manager.CheckAsync(now, token);
        LogHealthCheck(timer, "Repeater check");
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        var result = await PostGraphqlQueryAsync(
            client,
            "{ repeaterActivityFindings(first: 1) { edges { node { nodeId lastAdvert lastForwarding reportingObservers usualObservers coverageUnknown limitSeconds } } } }",
            new { },
            token
        );
        var node = result
            .GetProperty("data")
            .GetProperty("repeaterActivityFindings")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.False(node.GetProperty("coverageUnknown").GetBoolean());
        Assert.Equal(1, node.GetProperty("reportingObservers").GetInt32());
        Assert.Equal(1, node.GetProperty("usualObservers").GetInt32());
        Assert.Equal(50 * 3600, node.GetProperty("limitSeconds").GetInt64());
        Assert.Equal(JsonValueKind.Null, node.GetProperty("lastForwarding").ValueKind);
        Assert.Equal(
            (now - Duration.FromDays(3)).ToDateTimeOffset(),
            node.GetProperty("lastAdvert").GetDateTimeOffset()
        );
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(
                gateway.Urls.Single(),
                "repeater-activity",
                node.GetProperty("nodeId").GetGuid(),
                token
            );
        }
        var deletions = Deletions(database, now);
        var preview = (
            await deletions.DeleteAsync(new(PublicKey(repeater), false, default), token)
        ).Match(
            left: refused => throw new InvalidOperationException(refused.Reason),
            right: report => report
        );
        Assert.Equal(1, preview.Findings);
        var removed = (
            await deletions.DeleteAsync(
                new(PublicKey(repeater), false, Option.Some(preview.Preview)),
                token
            )
        ).Match(
            left: refused => throw new InvalidOperationException(refused.Reason),
            right: report => report
        );
        Assert.True(removed.Applied);
        await using var db = database.CreateDbContext();
        Assert.False(await db.RepeaterActivityFindings.AnyAsync(token));
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_exposes_receiver_evidence_until_moderated()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        using var peer = AdvertSigningKey.Generate();
        var seed = await SeedReceptionSceneAsync(database, now, candidate, [peer], token);
        foreach (var offset in new[] { 2, 1 })
        {
            var start = now - Duration.FromHours(offset);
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
        var times = new List<TimeSpan>();
        var reads = new TrafficReadInterceptor(
            measure: HealthQualificationEnabled ? times.Add : null
        );
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        var manager = new ObserverReceptionManager(factory, clock, new());
        for (var pass = 0; pass < 2; pass++)
        {
            times.Clear();
            var timer = HealthQualificationTimer();
            await manager.CheckAsync(now, token);
            if (timer is { } measured)
            {
                output.WriteLine(
                    $"Receiver check {pass}: {measured.Elapsed.TotalMilliseconds:F1} ms, {times.Count} commands, {times.Sum(t => t.TotalMilliseconds):F1} ms provider execution"
                );
            }
        }
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        async Task<JsonElement> Page()
        {
            var result = await PostGraphqlQueryAsync(
                client,
                "{ observerReceptionFindings(first: 1) { edges { node { observerId receptions expectedReceptions insufficientEvidence noiseFloor } } } }",
                new { },
                token
            );
            return result
                .GetProperty("data")
                .GetProperty("observerReceptionFindings")
                .GetProperty("edges");
        }
        var node = (await Page())[0].GetProperty("node");
        Assert.Equal(seed.CandidateId, node.GetProperty("observerId").GetGuid());
        Assert.False(node.GetProperty("insufficientEvidence").GetBoolean());
        Assert.Equal(0, node.GetProperty("receptions").GetInt64());
        Assert.Equal(2 * ReceptionPerHour, node.GetProperty("expectedReceptions").GetInt64());
        Assert.Equal(JsonValueKind.Null, node.GetProperty("noiseFloor").ValueKind);
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(
                gateway.Urls.Single(),
                "observer-reception",
                seed.CandidateId,
                token
            );
        }
        await using var db = database.CreateDbContext();
        db.IdentityPolicies.Add(
            new IdentityPolicy { PublicKey = candidate.PublicKey.ToArray(), Excluded = true }
        );
        await db.SaveChangesAsync(token);
        Assert.Equal(0, (await Page()).GetArrayLength());
        db.IdentityPolicies.Remove(await db.IdentityPolicies.SingleAsync(token));
        await db.SaveChangesAsync(token);
        Assert.Equal(1, (await Page()).GetArrayLength());
        await new ObserverReportManager(database, clock).CheckAsync(
            new(now + Duration.FromMinutes(3), false),
            token
        );
        Assert.Equal(0, (await Page()).GetArrayLength());
        Assert.Null((await db.ObserverReceptionFindings.SingleAsync(token)).RecoveredAt);
    }

    [PgmqFact]
    public async Task Network_health_uses_arrival_cadence_without_measurements_or_replayed_status()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var start = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(start);
        var key = new string('b', 64);
        await using var db = database.CreateDbContext();
        var status = new ObserverStatusManager(db, clock);
        async Task Deliver(int reported, int arrived)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp = (start + Duration.FromSeconds(reported)).ToDateTimeOffset(),
                }
            );
            await status.RecordStatusAsync(
                new(
                    [.. payload],
                    new(
                        "mqtt",
                        "TST",
                        key,
                        (start + Duration.FromSeconds(arrived)).ToDateTimeOffset()
                    )
                ),
                token
            );
        }
        await Deliver(-300, 0);
        await Deliver(-290, 15);
        var manager = new ObserverReportManager(database, clock);
        await manager.CheckAsync(new(start + Duration.FromSeconds(25), false), token);
        Assert.Empty(await db.ObserverReportFindings.ToArrayAsync(token));
        await Deliver(-280, 30);
        await Deliver(-290, 149);
        await manager.CheckAsync(new(start + Duration.FromSeconds(150), false), token);
        var gap = await db.ObserverReportFindings.SingleAsync(token);
        Assert.Equal(15, gap.ExpectedStatusSeconds);
        Assert.Equal(start + Duration.FromSeconds(30), gap.LastStatusArrival);
        Assert.Null(gap.ExpectedPacketSeconds);
        Assert.False(await db.DeviceMeasurements.AnyAsync(token));
    }

    [PgmqFact]
    public async Task Network_health_checks_a_synthetic_month_without_per_observer_queries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var end = DateTimeOffset.UnixEpoch.AddYears(55).AddDays(QualificationDays);
        await SeedTrafficQualificationAsync(database, end.AddDays(-QualificationDays), token);
        var now = Instant.FromDateTimeOffset(end.AddHours(3));
        var clock = new FixedAssessmentClock(now);
        var times = new List<TimeSpan>();
        var arrivalReads = 0;
        var reads = new TrafficReadInterceptor(
            inspect: command =>
            {
                if (command.CommandText.Contains("packet_receptions"))
                {
                    // Bound each observer's history, not just the outer result.
                    arrivalReads++;
                    var sql = command.CommandText;
                    Assert.DoesNotContain("ROW_NUMBER()", sql);
                    var start = sql.IndexOf("JOIN LATERAL (", StringComparison.Ordinal);
                    Assert.True(start >= 0);
                    var joinEnd = sql.IndexOf("ON TRUE", start, StringComparison.Ordinal);
                    Assert.True(joinEnd > start);
                    var arrivals = sql[start..joinEnd];
                    Assert.Contains("FROM packet_receptions", arrivals);
                    Assert.Contains("LIMIT 64", arrivals);
                }
            },
            measure: HealthQualificationEnabled ? times.Add : null
        );
        var factory = new ChannelReadTestFactory(() => database.CreateDbContext(reads));
        for (var pass = 0; pass < 2; pass++)
        {
            times.Clear();
            var before = reads.Count;
            var timer = HealthQualificationTimer();
            await new ObserverReportManager(factory, clock).CheckAsync(new(now, false), token);
            Assert.Equal(pass + 1, arrivalReads);
            if (timer is { } measured)
            {
                output.WriteLine(
                    $"Observer check {pass}: {measured.Elapsed.TotalMilliseconds:F1} ms, {times.Count} commands, {times.Sum(t => t.TotalMilliseconds):F1} ms provider execution"
                );
            }
            Assert.True(reads.Count - before < 8, "The check should batch the eight observers.");
            times.Clear();
            before = reads.Count;
            timer = HealthQualificationTimer();
            var page = await new ObserverReportReadManager(factory, database.Policy).ReadAsync(
                new(21, default),
                token
            );
            if (timer is not null)
            {
                output.WriteLine(
                    $"Observer page: {timer.Elapsed.TotalMilliseconds:F1} ms, {times.Sum(t => t.TotalMilliseconds):F1} ms provider execution"
                );
            }
            Assert.Equal(1, reads.Count - before);
            Assert.Equal(8, page.Length);
            Assert.All(page, f => Assert.Null(f.LastStatusArrival));
        }
    }

    [PgmqFact]
    public async Task Network_health_concurrent_checks_and_restart_keep_observer_gaps_open()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        await SeedObserverReportGapsAsync(database, clock, now, checks: 8, token);
        await using var db = database.CreateDbContext();
        var ids = await db.ObserverReportFindings.Select(f => f.Id).ToArrayAsync(token);
        Assert.Equal(3, ids.Length);
        // A restart before MQTT subscribes is not a recovery or a new outage.
        var committed = new HourCommit();
        using var mqtt = CreateMaintenanceConsumer(database);
        using var worker = CreateHourlyCompaction(
            database,
            clock,
            mqtt,
            now,
            reports: new ObserverReportManager(
                new ChannelReadTestFactory(() => database.CreateDbContext(committed)),
                clock
            )
        );
        await worker.StartAsync(token);
        try
        {
            await committed.Completed.Task.WaitAsync(token);
        }
        finally
        {
            await worker.StopAsync(token);
        }
        var after = await db.ObserverReportFindings.AsNoTracking().ToArrayAsync(token);
        Assert.Equal(ids.Order(), after.Select(f => f.Id).Order());
        Assert.All(after, finding =>
        {
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
        });
    }

    [PgmqFact]
    [Trait("Category", "NetworkHealthBrowser")]
    public async Task Network_health_pages_shared_gaps_and_hides_excluded_subjects()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var clock = new FixedAssessmentClock(now);
        var observers = await SeedObserverReportGapsAsync(database, clock, now, checks: 1, token);
        await using var db = database.CreateDbContext();
        var status = new ObserverStatusManager(db, clock);
        db.IdentityPolicies.Add(
            new IdentityPolicy
            {
                PublicKey = Convert.FromHexString(observers[0].PublicKey),
                Excluded = true,
            }
        );
        await db.SaveChangesAsync(token);
        await using var gateway = BuildLiveGateway(database, clock: clock);
        await StartLiveGatewayAsync(gateway, token);
        using var client = LiveHttpClient(gateway);
        async Task<JsonElement> Page(string? after)
        {
            var result = await PostGraphqlQueryAsync(
                client,
                """
                query Health($after: Cursor) {
                  observerReportFindings(first: 1, after: $after) {
                    pageInfo { hasNextPage endCursor }
                    edges { node { id observerId observerName regionCodes assessment severity
                      detectedAt checkedAt recoveredAt lastStatusArrival lastPacketArrival
                      expectedStatusSeconds expectedPacketSeconds } }
                  }
                }
                """,
                new { after },
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty("observerReportFindings");
        }
        var first = await Page(null);
        Assert.True(first.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var second = await Page(first.GetProperty("pageInfo").GetProperty("endCursor").GetString());
        Assert.False(second.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var names = new HashSet<string?>();
        foreach (var page in new[] { first, second })
        {
            var node = Assert
                .Single(page.GetProperty("edges").EnumerateArray())
                .GetProperty("node");
            Assert.Equal("INGESTION_FAILURE", node.GetProperty("assessment").GetString());
            Assert.Equal(JsonValueKind.Null, node.GetProperty("lastPacketArrival").ValueKind);
            Assert.Equal(60, node.GetProperty("expectedStatusSeconds").GetInt64());
            names.Add(node.GetProperty("observerName").GetString());
        }
        Assert.True(names.SetEquals(observers.Skip(1).Select(o => o.Name)));
        var invalid = await PostGraphqlQueryAsync(
            client,
            "{ observerReportFindings(after: \"wrong\") { pageInfo { hasNextPage } } }",
            new { },
            token
        );
        Assert.Equal(
            "INVALID_CURSOR",
            invalid
                .GetProperty("errors")[0]
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );
        if (Environment.GetEnvironmentVariable("PULSAS_HEALTH_WEB_SMOKE") == "1")
        {
            await browser.CheckAsync(
                gateway.Urls.Single(),
                "network-health",
                first
                    .GetProperty("edges")[0]
                    .GetProperty("node")
                    .GetProperty("observerId")
                    .GetGuid(),
                token
            );
        }
        foreach (var seconds in new[] { 10, 70 })
        {
            var at = (now + Duration.FromSeconds(seconds)).ToDateTimeOffset();
            await status.RecordStatusAsync(
                new(
                    [.. ObserverReports.Status(observers[1], "online", at)],
                    new("mqtt", "TST", observers[1].PublicKey, at)
                ),
                token
            );
        }
        await new ObserverReportManager(database, clock).CheckAsync(
            new(now + Duration.FromSeconds(75), false),
            token
        );
        Assert.Equal(
            1,
            await db.ObserverReportFindings.CountAsync(f => f.RecoveredAt != null, token)
        );
        var maintenance = new TrafficCompactionManager(
            database,
            new("01:00:00", "1.00:00:00"),
            database.Policy
        );
        await maintenance.ExpireAsync(new(now + Duration.FromDays(2)), token);
        Assert.Equal(2, await db.ObserverReportFindings.CountAsync(token));
        Assert.All(await db.ObserverReportFindings.ToArrayAsync(token), f =>
            Assert.Null(f.RecoveredAt)
        );
    }

    // Real observer statuses long enough to miss the feed, then the requested number
    // of independent report checks on the same interruption. One check seeds the
    // pageable occurrences; eight let the checks race before either commits.
    private static async Task<ImmutableArray<ObserverIdentity>> SeedObserverReportGapsAsync(
        TestDatabase database,
        IClock clock,
        Instant now,
        int checks,
        CancellationToken cancellationToken
    )
    {
        var observers = ObserverReports.CreateObservers(3, cancellationToken);
        await using var db = database.CreateDbContext();
        var status = new ObserverStatusManager(db, clock);
        foreach (var observer in observers)
        {
            for (var n = 0; n < 12; n++)
            {
                var at = (now - Duration.FromMinutes(30 - n)).ToDateTimeOffset();
                await status.RecordStatusAsync(
                    new(
                        [.. ObserverReports.Status(observer, "online", at)],
                        new("mqtt", "TST", observer.PublicKey, at)
                    ),
                    cancellationToken
                );
            }
        }
        await Task.WhenAll(
            Enumerable
                .Range(0, checks)
                .Select(_ =>
                    new ObserverReportManager(database, clock).CheckAsync(
                        new(now, true, ["TST"], now - Duration.FromMinutes(18)),
                        cancellationToken
                    )
                )
        );
        return observers;
    }

    // Timing and allocation output, and the callbacks that collect it, describe an
    // opt-in qualification run. Ordinary correctness runs keep every assertion
    // without clocks, allocation counters or logging-only queries.
    private static bool HealthQualificationEnabled =>
        Environment.GetEnvironmentVariable("PULSAS_HEALTH_QUALIFY") == "1";

    private static Stopwatch? HealthQualificationTimer() =>
        HealthQualificationEnabled ? Stopwatch.StartNew() : null;

    // One qualification-only line per detector: elapsed time, plus the reader commands
    // it issued when the caller tracks them. Provider execution sums and allocation
    // counters stay explicit at their own sites.
    private void LogHealthCheck(Stopwatch? timer, string label, int? commands = null)
    {
        if (timer is not { } measured)
        {
            return;
        }
        output.WriteLine(
            commands is { } issued
                ? $"{label}: {measured.Elapsed.TotalMilliseconds:F1} ms, {issued} commands"
                : $"{label}: {measured.Elapsed.TotalMilliseconds:F1} ms"
        );
    }
}
