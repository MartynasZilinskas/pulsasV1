using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Observers;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Resolution_decline_warns_for_region_and_width_with_a_new_collision()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedResolutionSmokeAsync(database, now, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal("TST", finding.RegionCode);
        Assert.Equal(2, finding.PrefixBytes);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
        Assert.Equal(3, finding.BaselineDays);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Equal(from, finding.From);
        Assert.Equal(end, finding.To);
        // The bounds cover only the three days that actually carried this key.
        Assert.Equal(from - Duration.FromDays(3), finding.BaselineFrom);
        Assert.Equal(end - Duration.FromDays(1), finding.BaselineTo);
        Assert.Equal(0.8m, finding.FirstBaselineRate);
        Assert.Equal(0.8m, finding.SecondBaselineRate);
        Assert.False(finding.CoverageUnknown);
        // Twenty of forty eligible hops resolve in each current hour.
        Assert.Equal(40, finding.Current.Resolved);
        Assert.Equal(40, finding.Current.Ambiguous);
        Assert.Equal(80, finding.Current.Resolved + finding.Current.Ambiguous);
        // The three paired days hold exact totals: six hours at 32 of 40.
        Assert.Equal(192, finding.Baseline.Resolved);
        Assert.Equal(48, finding.Baseline.Ambiguous);
        Assert.Equal(240, finding.Baseline.Resolved + finding.Baseline.Ambiguous);
        Assert.Equal(5, finding.Prefixes.Length);
        Assert.Equal("a1b2", finding.Prefixes[0]);
        Assert.Equal(["a1b2"], finding.NewCollisions);
    }

    [PgmqFact]
    public async Task Resolution_decline_requires_the_drop_in_both_completed_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // The first hour dropped, the second still resolves at its usual share.
        await SeedResolutionSceneAsync(
            database,
            now,
            new(CurrentSecondResolved: 32, CurrentSecondAmbiguous: 8),
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ResolutionDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Resolution_decline_requires_thirty_eligible_hops_in_both_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // Only twenty-five eligible hops in the first hour is not a measured drop.
        await SeedResolutionSceneAsync(
            database,
            now,
            new(CurrentFirstResolved: 15, CurrentFirstAmbiguous: 10),
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ResolutionDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Resolution_decline_leaves_unsupported_hops_outside_the_denominator()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // Forty eligible hops stay fully resolved even beside a thousand unsupported.
        await SeedResolutionSceneAsync(
            database,
            now,
            new(
                CurrentFirstResolved: 40,
                CurrentFirstAmbiguous: 0,
                CurrentSecondResolved: 40,
                CurrentSecondAmbiguous: 0,
                CurrentUnsupported: 1000
            ),
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ResolutionDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Resolution_decline_recovers_within_ten_points_and_keeps_the_confirmed_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedResolutionSmokeAsync(database, now, token);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        // Seventy percent is exactly ten points below the eighty percent baseline.
        var healthy = ResolutionDetail(
            database.Policy.MinimumBytes,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 28, 12)],
                [new ResolutionPrefix("a1b2", 8, [Guid.NewGuid(), Guid.NewGuid()])]
            )
        );
        await SetResolutionDetailAsync(
            database,
            [from, from + Duration.FromHours(1)],
            healthy,
            token
        );

        var later = now + Duration.FromMinutes(10);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        Assert.False(finding.CoverageUnknown);
        // Closing preserves the confirmed warning counts rather than the healthy ones.
        Assert.Equal(40, finding.Current.Resolved);
        Assert.Equal(40, finding.Current.Ambiguous);
        Assert.Equal(192, finding.Baseline.Resolved);
        Assert.Equal(["a1b2"], finding.NewCollisions);
    }

    [PgmqFact]
    public async Task Resolution_decline_incomplete_hour_keeps_the_occurrence_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedResolutionSmokeAsync(database, now, token);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        // A legacy or damaged detail makes the hour unreadable, not a zero.
        await SetResolutionDetailAsync(database, [from + Duration.FromHours(1)], null, token);

        var later = now + Duration.FromMinutes(10);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        // Last confirmed evidence is preserved while coverage is unknown.
        Assert.Equal(from, finding.From);
        Assert.Equal(end, finding.To);
        Assert.Equal(40, finding.Current.Resolved);
        Assert.Equal(40, finding.Current.Ambiguous);
        Assert.Equal(["a1b2"], finding.NewCollisions);
    }

    [PgmqFact]
    public async Task Resolution_decline_policy_and_pruning_keep_coverage_honest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var other = new HopPrefixPolicy(database.Policy.MinimumBytes == 3 ? 2 : 3);
        await SeedResolutionSceneAsync(database, now, new(Minimum: other.MinimumBytes), token);

        // The active policy has no hours at this minimum, so it cannot claim a decline.
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.Empty(await db.ResolutionDeclineFindings.ToArrayAsync(token));
        }

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now), other)
            .CheckAsync(now, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.ResolutionDeclineFindings.ToArrayAsync(token));
            Assert.Equal(other.MinimumBytes, finding.MinimumHopPrefixBytes);
            Assert.True(finding.Open);
        }

        // A pruned hour makes the same occurrence uncertain but never recovers it.
        var later = now + Duration.FromMinutes(10);
        await AddResolutionPruneAsync(database, from + Duration.FromHours(1), token);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(later), other)
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.ResolutionDeclineFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Equal(later, finding.CheckedAt);
            Assert.Equal(40, finding.Current.Resolved);
        }

        // Another policy's run must not touch this policy's occurrence.
        var activeAt = later + Duration.FromMinutes(10);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(activeAt))
            .CheckAsync(activeAt, token);
        await using var assert = database.CreateDbContext();
        var unchanged = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.Equal(later, unchanged.CheckedAt);
        Assert.Equal(other.MinimumBytes, unchanged.MinimumHopPrefixBytes);
    }

    [PgmqFact]
    public async Task Resolution_decline_separates_regions_and_widths()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedRegionAsync(database, token);
        await AddResolutionRegionAsync(database, "TS2", token);
        var minimum = database.Policy.MinimumBytes;
        var observer = await SeedResolutionObserverAsync(database, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        var baseline = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 32, 8), new ResolutionWidth(3, 32, 8)],
                [
                    new ResolutionPrefix("b2c3", 16, [Guid.NewGuid()]),
                    new ResolutionPrefix("b2c3d4", 16, [Guid.NewGuid()]),
                ]
            ),
            new ResolutionRegion(
                "TS2",
                [new ResolutionWidth(2, 32, 8)],
                [new ResolutionPrefix("b5c6", 8, [Guid.NewGuid()])]
            )
        );
        await SeedResolutionDaysAsync(database, from, observer, baseline, minimum, 3, token);
        // TST width two and TS2 width two decline; TST width three stays healthy.
        var current = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 20, 20), new ResolutionWidth(3, 32, 8)],
                [
                    new ResolutionPrefix("a1b2", 20, [Guid.NewGuid(), Guid.NewGuid()]),
                    new ResolutionPrefix("c1d2", 8, [Guid.NewGuid()]),
                    new ResolutionPrefix("a1b2c3", 8, [Guid.NewGuid()]),
                ]
            ),
            new ResolutionRegion(
                "TS2",
                [new ResolutionWidth(2, 20, 20)],
                [new ResolutionPrefix("d4e5", 20, [Guid.NewGuid(), Guid.NewGuid()])]
            )
        );
        await SeedResolutionHourAsync(database, from, observer, current, minimum, token);
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            current,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var findings = await assert
            .ResolutionDeclineFindings.OrderBy(finding => finding.RegionCode)
            .ThenBy(finding => finding.PrefixBytes)
            .ToArrayAsync(token);
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, finding =>
            finding is { RegionCode: "TST", PrefixBytes: 2, Open: true }
        );
        Assert.Contains(findings, finding =>
            finding is { RegionCode: "TS2", PrefixBytes: 2, Open: true }
        );
        Assert.DoesNotContain(findings, finding =>
            finding is { RegionCode: "TST", PrefixBytes: 3 }
        );
        Assert.Equal(
            ["a1b2"],
            findings.Single(finding => finding.RegionCode == "TST").NewCollisions
        );
        Assert.Equal(
            ["d4e5"],
            findings.Single(finding => finding.RegionCode == "TS2").NewCollisions
        );
    }

    [PgmqFact]
    public async Task Resolution_decline_does_not_borrow_a_baseline_from_another_width()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedRegionAsync(database, token);
        var minimum = database.Policy.MinimumBytes;
        var observer = await SeedResolutionObserverAsync(database, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        // Only width three has three paired days; those busy days must not become
        // the baseline for width two.
        var baseline = ResolutionDetail(
            minimum,
            new ResolutionRegion("TST", [new ResolutionWidth(3, 32, 8)])
        );
        await SeedResolutionDaysAsync(database, from, observer, baseline, minimum, 3, token);
        var current = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 20, 20), new ResolutionWidth(3, 32, 8)],
                [new ResolutionPrefix("a1b2", 20, [Guid.NewGuid(), Guid.NewGuid()])]
            )
        );
        await SeedResolutionHourAsync(database, from, observer, current, minimum, token);
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            current,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Resolution_decline_sustained_degradation_cannot_become_its_own_recovery_baseline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var observer = await SeedResolutionSceneAsync(database, now, new(), token);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var confirmedFrom = HistoryRetention.Hour(now) - Duration.FromHours(2);
        var minimum = database.Policy.MinimumBytes;

        // Eight days later every rolling baseline day is itself degraded to fifty
        // percent. The original confirmed baseline was eighty percent.
        var later = now + Duration.FromDays(8);
        var from = HistoryRetention.Hour(later) - Duration.FromHours(2);
        var degraded = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 20, 20)],
                ResolutionCurrentPrefixes(
                    20,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]
                )
            )
        );
        await SeedResolutionDaysAsync(database, from, observer, degraded, minimum, 7, token);
        await SeedResolutionHourAsync(database, from, observer, degraded, minimum, token);
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            degraded,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.ResolutionDeclineFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(later, finding.CheckedAt);
            Assert.False(finding.CoverageUnknown);
            // The confirmed original measurements stay authoritative.
            Assert.Equal(confirmedFrom, finding.From);
            Assert.Equal(40, finding.Current.Resolved);
            Assert.Equal(0.8m, finding.FirstBaselineRate);
            Assert.Equal(0.8m, finding.SecondBaselineRate);
            Assert.Equal("a1b2", finding.Prefixes[0]);
        }

        // The next day is seeded healthy through the normal hour helper; the degraded
        // hours are left untouched. Seventy percent is within ten points of the
        // original eighty percent for the same clock pair.
        var recoveredAt = later + Duration.FromDays(1);
        var recoveredFrom = HistoryRetention.Hour(recoveredAt) - Duration.FromHours(2);
        var healthy = ResolutionDetail(
            minimum,
            new ResolutionRegion("TST", [new ResolutionWidth(2, 28, 12)])
        );
        await SeedResolutionHourAsync(database, recoveredFrom, observer, healthy, minimum, token);
        await SeedResolutionHourAsync(
            database,
            recoveredFrom + Duration.FromHours(1),
            observer,
            healthy,
            minimum,
            token
        );
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(recoveredAt))
            .CheckAsync(recoveredAt, token);

        await using var assert = database.CreateDbContext();
        var recovered = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.Null(recovered.Open);
        Assert.Equal(recoveredAt, recovered.RecoveredAt);
        Assert.Equal(confirmedFrom, recovered.From);
        Assert.Equal(40, recovered.Current.Resolved);
    }

    [PgmqFact]
    public async Task Resolution_decline_different_clock_pair_needs_pre_occurrence_baseline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var observer = await SeedResolutionSceneAsync(database, now, new(), token);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var minimum = database.Policy.MinimumBytes;
        // This clock pair normally runs at sixty-five percent, below the original
        // occurrence's eighty percent.
        var normal = ResolutionDetail(
            minimum,
            new ResolutionRegion("TST", [new ResolutionWidth(2, 26, 14)])
        );
        // These normal days are only during the occurrence, so they may establish the
        // rolling history but not the fixed level before the occurrence.
        var later = now + Duration.FromDays(5) + Duration.FromHours(4);
        var laterFrom = HistoryRetention.Hour(later) - Duration.FromHours(2);
        for (var offset = 1; offset <= 4; offset++)
        {
            var start = laterFrom - Duration.FromDays(offset);
            await SeedResolutionHourAsync(database, start, observer, normal, minimum, token);
            await SeedResolutionHourAsync(
                database,
                start + Duration.FromHours(1),
                observer,
                normal,
                minimum,
                token
            );
        }
        await SeedResolutionHourAsync(database, laterFrom, observer, normal, minimum, token);
        await SeedResolutionHourAsync(
            database,
            laterFrom + Duration.FromHours(1),
            observer,
            normal,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = Assert.Single(await db.ResolutionDeclineFindings.ToArrayAsync(token));
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(40, finding.Current.Resolved);
        }

        // Three matched days before the occurrence establish the fixed level for
        // this different clock pair. Sixty-five percent recovers against that level
        // even though it is more than ten points below the original eighty percent.
        var occurrenceFrom = HistoryRetention.Hour(now) - Duration.FromHours(2);
        for (var offset = 1; offset <= 3; offset++)
        {
            var start = occurrenceFrom - Duration.FromDays(offset + 1) + Duration.FromHours(4);
            await SeedResolutionHourAsync(database, start, observer, normal, minimum, token);
            await SeedResolutionHourAsync(
                database,
                start + Duration.FromHours(1),
                observer,
                normal,
                minimum,
                token
            );
        }
        var recoveredAt = later + Duration.FromMinutes(10);
        await ResolutionDeclineDetector(database, new FixedAssessmentClock(recoveredAt))
            .CheckAsync(recoveredAt, token);

        await using var assert = database.CreateDbContext();
        var recovered = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.Null(recovered.Open);
        Assert.Equal(recoveredAt, recovered.RecoveredAt);
        Assert.False(recovered.CoverageUnknown);
    }

    [PgmqFact]
    public async Task Resolution_decline_legacy_missing_baseline_cannot_create_a_new_missing_share()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedRegionAsync(database, token);
        var minimum = database.Policy.MinimumBytes;
        var observer = await SeedResolutionObserverAsync(database, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        // The legacy baseline has unknown hops but no missing breakdown.
        var baseline = ResolutionDetail(
            minimum,
            new ResolutionRegion("TST", [new ResolutionWidth(2, 32, 0, Unknown: 8)], [])
        );
        await SeedResolutionDaysAsync(database, from, observer, baseline, minimum, 3, token);
        var current = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 20, 8, Unknown: 12)],
                [new ResolutionPrefix("a1b2", 8, [Guid.NewGuid(), Guid.NewGuid()])],
                [new ResolutionMissingPrefix("e6f7", 12)]
            )
        );
        await SeedResolutionHourAsync(database, from, observer, current, minimum, token);
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            current,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        // The new ambiguous prefix is affected; the missing prefix is not claimed
        // because the baseline breakdown is incomplete.
        Assert.Equal(["a1b2"], finding.Prefixes);
        Assert.Equal(["a1b2"], finding.NewCollisions);
    }

    [PgmqFact]
    public async Task Resolution_decline_ranks_new_prefixes_above_unchanged_high_shares_and_includes_missing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedRegionAsync(database, token);
        var minimum = database.Policy.MinimumBytes;
        var observer = await SeedResolutionObserverAsync(database, token);
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        // A high ambiguous and a high missing prefix keep their share of eligible
        // hops on both sides of the decline, so neither is an affected prefix.
        var baseline = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 33, 8, Unknown: 3)],
                [new ResolutionPrefix("b2c3", 8, [Guid.NewGuid()])],
                [new ResolutionMissingPrefix("d4e5", 3)]
            )
        );
        await SeedResolutionDaysAsync(database, from, observer, baseline, minimum, 3, token);
        var current = ResolutionDetail(
            minimum,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, 20, 12, Unknown: 12)],
                [
                    new ResolutionPrefix("b2c3", 8, [Guid.NewGuid()]),
                    new ResolutionPrefix("a1b2", 4, [Guid.NewGuid(), Guid.NewGuid()]),
                ],
                [new ResolutionMissingPrefix("d4e5", 3), new ResolutionMissingPrefix("e6f7", 9)]
            )
        );
        await SeedResolutionHourAsync(database, from, observer, current, minimum, token);
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            current,
            minimum,
            token
        );

        await ResolutionDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ResolutionDeclineFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Equal(["e6f7", "a1b2"], finding.Prefixes);
        Assert.DoesNotContain("b2c3", finding.Prefixes);
        Assert.DoesNotContain("d4e5", finding.Prefixes);
        Assert.Equal(["a1b2"], finding.NewCollisions);
    }

    // One warning region TST with one new collision. The caller only runs the detector
    // and inspects the occurrence it opens.
    private static async Task SeedResolutionSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        await SeedResolutionSceneAsync(database, now, new(), token);
    }

    private static async Task<Guid> SeedResolutionSceneAsync(
        TestDatabase database,
        Instant now,
        ResolutionSceneOptions options,
        CancellationToken token
    )
    {
        await SeedRegionAsync(database, token);
        var observer = await SeedResolutionObserverAsync(database, token);
        var prefix = options.Minimum ?? database.Policy.MinimumBytes;
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        var baselineCandidate = Guid.NewGuid();
        var baseline = ResolutionDetail(
            prefix,
            new ResolutionRegion(
                "TST",
                [new ResolutionWidth(2, options.BaselineResolved, options.BaselineAmbiguous)],
                [new ResolutionPrefix("b2c3", options.BaselineAmbiguous, [baselineCandidate])]
            )
        );
        await SeedResolutionDaysAsync(
            database,
            from,
            observer,
            baseline,
            prefix,
            options.BaselineDays,
            token
        );
        var firstCandidate = Guid.NewGuid();
        var secondCandidate = Guid.NewGuid();
        var fillers = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var current = ResolutionDetail(
            prefix,
            new ResolutionRegion(
                "TST",
                [
                    new ResolutionWidth(
                        2,
                        options.CurrentFirstResolved,
                        options.CurrentFirstAmbiguous,
                        Unsupported: options.CurrentUnsupported
                    ),
                ],
                ResolutionCurrentPrefixes(
                    options.CurrentFirstAmbiguous,
                    firstCandidate,
                    secondCandidate,
                    fillers
                )
            )
        );
        await SeedResolutionHourAsync(database, from, observer, current, prefix, token);
        var second = ResolutionDetail(
            prefix,
            new ResolutionRegion(
                "TST",
                [
                    new ResolutionWidth(
                        2,
                        options.CurrentSecondResolved,
                        options.CurrentSecondAmbiguous,
                        Unsupported: options.CurrentUnsupported
                    ),
                ],
                ResolutionCurrentPrefixes(
                    options.CurrentSecondAmbiguous,
                    firstCandidate,
                    secondCandidate,
                    fillers
                )
            )
        );
        await SeedResolutionHourAsync(
            database,
            from + Duration.FromHours(1),
            observer,
            second,
            prefix,
            token
        );
        return observer;
    }

    // The affected prefix carries most of the ambiguity. Four single-candidate
    // prefixes fill the bounded report without becoming possible new collisions.
    private static ResolutionPrefix[] ResolutionCurrentPrefixes(
        long ambiguous,
        Guid first,
        Guid second,
        Guid[] fillers
    )
    {
        if (ambiguous <= 0)
        {
            return [];
        }
        var fillerCount = (int)Math.Min(fillers.Length, Math.Max(0, ambiguous - 1));
        var affected = ambiguous - fillerCount;
        var prefixes = new List<ResolutionPrefix>(fillerCount + 1);
        if (affected > 0)
        {
            prefixes.Add(new("a1b2", affected, [first, second]));
        }
        for (var index = 0; index < fillerCount; index++)
        {
            prefixes.Add(new($"c{index + 1}02", 1, [fillers[index]]));
        }
        return [.. prefixes];
    }

    private static async Task SeedResolutionDaysAsync(
        TestDatabase database,
        Instant from,
        Guid observerId,
        string detail,
        int minimum,
        int days,
        CancellationToken token
    )
    {
        for (var offset = 1; offset <= days; offset++)
        {
            var first = from - Duration.FromDays(offset);
            await SeedResolutionHourAsync(database, first, observerId, detail, minimum, token);
            await SeedResolutionHourAsync(
                database,
                first + Duration.FromHours(1),
                observerId,
                detail,
                minimum,
                token
            );
        }
    }

    private static string ResolutionDetail(int minimum, params ResolutionRegion[] regions) =>
        JsonSerializer.Serialize(
            new
            {
                Version = 1,
                MinimumHopPrefixBytes = minimum,
                Regions = regions.Select(region => new
                {
                    Code = region.Code,
                    Widths = region.Widths.Select(width => new
                    {
                        Width = width.Width,
                        Resolved = width.Resolved,
                        Ambiguous = width.Ambiguous,
                        Unresolved = width.Unresolved,
                        Unknown = width.Unknown,
                        Pending = width.Pending,
                        Excluded = width.Excluded,
                        Unsupported = width.Unsupported,
                        Rejected = width.Rejected,
                    }),
                    Ambiguous = (region.Ambiguous ?? []).Select(prefix => new
                    {
                        Prefix = prefix.Prefix,
                        Count = prefix.Count,
                        CandidateIds = prefix.CandidateIds,
                    }),
                    Missing = (region.Missing ?? []).Select(prefix => new
                    {
                        Prefix = prefix.Prefix,
                        Count = prefix.Count,
                    }),
                }),
            }
        );

    private static async Task<Guid> SeedResolutionObserverAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var id = Guid.CreateVersion7();
        db.Observers.Add(
            new StoredObserver { Id = id, PublicKey = RandomNumberGenerator.GetBytes(32) }
        );
        await db.SaveChangesAsync(token);
        return id;
    }

    private static async Task AddResolutionRegionAsync(
        TestDatabase database,
        string code,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        db.Regions.Add(
            new Pulsas.Persistence.Regions.StoredRegion
            {
                Id = Guid.CreateVersion7(),
                Code = code,
                CountryCode = "LT",
            }
        );
        await db.SaveChangesAsync(token);
    }

    private static async Task SeedResolutionHourAsync(
        TestDatabase database,
        Instant start,
        Guid observerId,
        string detail,
        int minimum,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        db.TrafficHours.Add(
            new TrafficHour
            {
                Start = start,
                CompletedAt = start + Duration.FromHours(1),
                LinksCompletedAt = start + Duration.FromHours(1),
                LoopsCompletedAt = start + Duration.FromHours(1),
                MinimumHopPrefixBytes = minimum,
                Totals = "{}",
            }
        );
        db.ObserverTrafficHours.Add(
            new ObserverTrafficHour
            {
                Start = start,
                ObserverId = observerId,
                Totals = "{}",
                QualityDetail = detail,
            }
        );
        await db.SaveChangesAsync(token);
    }

    private static async Task SetResolutionDetailAsync(
        TestDatabase database,
        Instant[] starts,
        string? detail,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await db
            .ObserverTrafficHours.Where(row => starts.Contains(row.Start))
            .ExecuteUpdateAsync(
                update => update.SetProperty(row => row.QualityDetail, detail),
                token
            );
    }

    private static async Task AddResolutionPruneAsync(
        TestDatabase database,
        Instant start,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        db.TrafficPruningHours.Add(new TrafficPruningHour { Start = start });
        await db.SaveChangesAsync(token);
    }

    private static ResolutionDeclineManager ResolutionDeclineDetector(
        TestDatabase database,
        IClock clock
    ) => ResolutionDeclineDetector(database, clock, database.Policy);

    private static ResolutionDeclineManager ResolutionDeclineDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy policy
    ) => new(database, clock, policy);

    private record ResolutionSceneOptions(
        int CurrentFirstResolved = 20,
        int CurrentFirstAmbiguous = 20,
        int CurrentSecondResolved = 20,
        int CurrentSecondAmbiguous = 20,
        int BaselineResolved = 32,
        int BaselineAmbiguous = 8,
        int BaselineDays = 3,
        long CurrentUnsupported = 0,
        int? Minimum = null
    );

    private record ResolutionWidth(
        int Width,
        long Resolved,
        long Ambiguous = 0,
        long Unknown = 0,
        long Unresolved = 0,
        long Pending = 0,
        long Excluded = 0,
        long Unsupported = 0,
        long Rejected = 0
    );

    private record ResolutionPrefix(string Prefix, long Count, Guid[] CandidateIds);

    private record ResolutionMissingPrefix(string Prefix, long Count);

    private record ResolutionRegion(
        string Code,
        ResolutionWidth[] Widths,
        ResolutionPrefix[]? Ambiguous = null,
        ResolutionMissingPrefix[]? Missing = null
    );
}
