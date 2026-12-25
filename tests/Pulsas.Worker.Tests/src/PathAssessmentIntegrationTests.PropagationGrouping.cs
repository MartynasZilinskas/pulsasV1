using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.Persistence.Analytics;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    // One appearance, one anchor and every far end at the same point. The first check
    // has no prior positions; the repeat reads the members just written.
    [PgmqFact]
    public async Task Propagation_dense_burst_groups_every_pair_and_repeat_reuses_the_appearance()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var anchor = Guid.CreateVersion7();
        var targets = Enumerable.Range(0, 512).Select(_ => Guid.CreateVersion7()).ToArray();
        var nodes = targets.Select(target => (target, 27.0, 55.0)).Append((anchor, 25.0, 55.0));
        await SeedNodesAsync(database, nodes, token);
        var links = targets
            .Select(target => GroupedLink(database, anchor, target, now, now))
            .ToArray();
        await SeedPropagationLinksAsync(database, token, links);
        var expected = links.Select(link => link.Id).ToHashSet();
        var checks = new[] { (now, "initial"), (now + Duration.FromHours(1), "repeat") };

        foreach (var (at, label) in checks)
        {
            var allocated = HealthQualificationEnabled ? GC.GetTotalAllocatedBytes(true) : 0;
            var timer = HealthQualificationTimer();
            await NewPropagationDetector(database, new FixedAssessmentClock(at))
                .CheckAsync(at, token);
            if (timer is { } measured)
            {
                output.WriteLine(
                    $"{label}: {measured.Elapsed.TotalMilliseconds:F1} ms, "
                        + $"{GC.GetTotalAllocatedBytes(true) - allocated:N0} bytes allocated"
                );
            }
            var finding = await SinglePropagationAsync(database, token);
            Assert.Equal((now, at), (finding.DetectedAt, finding.CheckedAt));
            Assert.Null(finding.RecoveredAt);
            Assert.True(expected.SetEquals(finding.Members.Select(member => member.FindingId)));
            Assert.All(finding.Members, member => Assert.Equal(now, member.FirstObserved));
            Assert.All(finding.Members, member => Assert.Equal(now, member.LastObserved));
            Assert.All(finding.Members, member => Assert.False(member.PositionsChanged));
            Assert.All(finding.Members, member => Assert.False(member.CoverageChanged));
        }
    }

    // The first two seeds each match only the middle link. The middle seed sees
    // all five and must keep the first of two equally large three-hour windows.
    [PgmqFact]
    public async Task Propagation_tied_grouping_windows_keep_the_first_window()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var anchor = Guid.CreateVersion7();
        var farEnds = Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7()).ToArray();
        await SeedNodesAsync(
            database,
            [
                (anchor, 25, 55),
                (farEnds[0], 27.7047, 55),
                (farEnds[1], 26.6476, 55.3501),
                (farEnds[2], 27, 55),
                (farEnds[3], 26.6476, 54.6499),
                (farEnds[4], 26.8434, 54.8444),
            ],
            token
        );
        var links = farEnds
            .Select(
                (far, index) =>
                    PropagationLink(
                        database,
                        anchor,
                        far,
                        now,
                        now - Duration.FromHours(4 - index),
                        now
                    )
            )
            .ToArray();
        await SeedPropagationLinksAsync(database, token, links);

        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        var finding = await SinglePropagationAsync(database, token);
        var winner = links.Take(4).Select(link => link.Id).ToHashSet();
        Assert.True(winner.SetEquals(finding.Members.Select(member => member.FindingId)));
    }

    // Three pairs share one geometry. Two reverse; both endpoints of the second also
    // translate, so the length still matches and only prior positions can flag it.
    [PgmqFact]
    public async Task Propagation_reversed_links_use_prior_positions_after_both_endpoints_move()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var froms = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).ToArray();
        var tos = Enumerable.Range(0, 3).Select(_ => Guid.CreateVersion7()).ToArray();
        var nodes = froms
            .Select(node => (node, 25.0, 55.0))
            .Concat(tos.Select(node => (node, 27.0, 55.0)));
        await SeedNodesAsync(database, nodes, token);
        var forwards = froms
            .Select((source, index) => GroupedLink(database, source, tos[index], now, now))
            .ToArray();
        await SeedPropagationLinksAsync(database, token, forwards);
        await NewPropagationDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var eventId = (await SinglePropagationAsync(database, token)).Id;

        var later = now + Duration.FromHours(1);
        var reverses = new[]
        {
            GroupedLink(database, tos[0], froms[0], now, now),
            GroupedLink(database, tos[1], froms[1], now, now),
        };
        await using (var db = database.CreateDbContext())
        {
            foreach (var forward in forwards.Take(2))
            {
                var row = await db.DistantLinkFindings.SingleAsync(
                    item => item.Id == forward.Id,
                    token
                );
                row.Open = null;
                row.RecoveredAt = now;
            }
            (await db.MeshNodes.SingleAsync(row => row.Id == froms[1], token)).Location =
                DistantPoint(25.03, 55.0);
            (await db.MeshNodes.SingleAsync(row => row.Id == tos[1], token)).Location =
                DistantPoint(27.03, 55.0);
            db.DistantLinkFindings.AddRange(reverses);
            await db.SaveChangesAsync(token);
        }
        await NewPropagationDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        var moved = await SinglePropagationAsync(database, token);
        Assert.Equal(eventId, moved.Id);
        Assert.Equal((now, later), (moved.DetectedAt, moved.CheckedAt));
        Assert.Null(moved.RecoveredAt);
        Assert.True(
            new[] { reverses[0].Id, reverses[1].Id, forwards[2].Id }
                .ToHashSet()
                .SetEquals(moved.Members.Select(member => member.FindingId))
        );
        var translated = moved.Members.Single(member => member.FindingId == reverses[1].Id);
        Assert.True(translated.PositionsChanged);
        Assert.Equal(27.03, translated.FromLongitude);
        Assert.All(moved.Members.Where(member => member.FindingId != reverses[1].Id), member =>
            Assert.False(member.PositionsChanged)
        );
    }

    private static DistantLinkFinding GroupedLink(
        TestDatabase database,
        Guid from,
        Guid to,
        Instant firstObserved,
        Instant lastObserved
    )
    {
        var link = PropagationLink(database, from, to, lastObserved, firstObserved, lastObserved);
        // (25, 55) to (27, 55), also after translating both longitudes equally.
        link.DistanceKm = 127.55;
        return link;
    }

    private static async Task<PropagationFinding> SinglePropagationAsync(
        TestDatabase database,
        CancellationToken cancellationToken
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .PropagationFindings.Include(row => row.Members)
            .SingleAsync(cancellationToken);
    }

    private static async Task SeedNodesAsync(
        TestDatabase database,
        IEnumerable<(Guid Id, double Longitude, double Latitude)> nodes,
        CancellationToken cancellationToken
    )
    {
        await using var db = database.CreateDbContext();
        db.MeshNodes.AddRange(
            nodes.Select(node =>
                DistantNode(node.Id, node.Longitude, node.Latitude, PublicKey(0x91, 0x01))
            )
        );
        await db.SaveChangesAsync(cancellationToken);
    }
}
