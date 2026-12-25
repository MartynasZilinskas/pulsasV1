using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Night_gap_reports_repeated_overnight_silence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: true
        );

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(await db.NightGapFindings.ToArrayAsync(token));
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(scene.NodeId, finding.NodeId);
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(7, finding.CoveredNights);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
        Assert.False(finding.CoverageUnknown);
        Assert.True(finding.Solar);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);
        Assert.Equal(4, finding.Periods.Count);
        Assert.Equal(
            finding.Periods.Select(period => period.Sunrise).Order().ToArray(),
            finding.Periods.Select(period => period.Sunrise).ToArray()
        );
        Assert.All(finding.Periods, period =>
        {
            // The recurring silence runs from 22:00 to 05:00 UTC and spans the
            // darkest part of the local solar night.
            Assert.Equal(22, period.SilentFrom.InUtc().Hour);
            Assert.Equal(5, period.ReturnedAt.InUtc().Hour);
            Assert.True(period.Sunset < period.SilentFrom);
            Assert.True(period.ReturnedAt < period.Sunrise);
            Assert.InRange(period.Sunset.InUtc().Hour, 13, 15);
            Assert.InRange(period.Sunrise.InUtc().Hour, 5, 7);
            Assert.True(period.ForwardingHours > 0);
            Assert.True(period.AdvertHours > 0);
            Assert.Equal(1, period.ReportingObservers);
        });
    }

    [PgmqFact]
    public async Task Night_gap_labels_the_utc_fallback_without_a_position()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedNightGapSceneAsync(database, now, token, [0, 1, 2, 3], positioned: false);

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(await db.NightGapFindings.ToArrayAsync(token));
        Assert.False(finding.Solar);
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(7, finding.CoveredNights);
        Assert.All(finding.Periods, period =>
        {
            Assert.Equal(20, period.Sunset.InUtc().Hour);
            Assert.Equal(0, period.Sunset.InUtc().Minute);
            Assert.Equal(6, period.Sunrise.InUtc().Hour);
            Assert.Equal(0, period.Sunrise.InUtc().Minute);
            Assert.Equal(Duration.FromHours(10), period.Sunrise - period.Sunset);
        });
    }

    [PgmqFact]
    public async Task Night_gap_ignores_a_single_maintenance_window()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedNightGapSceneAsync(database, now, token, [0], positioned: true);

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_ignores_a_nightly_listener_outage()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        // The only listener stops feeding its summary during every silent span. Its
        // missing summaries explain the silence, so it is never a repeater occurrence.
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => scene.SilentStarts.Contains(row.Start))
                .ExecuteDeleteAsync(token);
        }

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_ignores_a_healthy_repeater_with_infrequent_adverts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // The repeater forwards through every night but advertises only every eighth
        // hour. Sparse adverts alone are not a disappearance.
        await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [],
            positioned: true,
            advertPeriodHours: 8
        );

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_ignores_regular_adverts_with_daytime_only_forwarding()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // The repeater forwards only during the day and advertises every eight hours,
        // so the night is normally quiet between two adverts. The observed cadence is
        // longer than that quiet stretch and it is not a disappearance.
        await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [],
            positioned: false,
            advertPeriodHours: 8,
            daytimeForwarding: true
        );

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_is_not_an_isolated_advert_loss()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(database, now, token, [], positioned: false);
        // Forwarding continues throughout every night while adverts stop. A missing
        // advert is not downtime and must stay out of the night-gap catalogue.
        var nightHours = NightGapNightHours(scene);
        await using (var db = database.CreateDbContext())
        {
            await db
                .LinkTrafficHours.Where(row =>
                    row.Evidence == LinkEvidenceKind.DirectAdvert && nightHours.Contains(row.Start)
                )
                .ExecuteDeleteAsync(token);
        }

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_keeps_an_occurrence_unknown_when_coverage_disappears()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        // Complete hours remain, but the listener summaries behind the silent nights
        // disappear. Missing data is not recovery.
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => scene.SilentStarts.Contains(row.Start))
                .ExecuteDeleteAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        await NewNightGapDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.NightGapFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(later, finding.CheckedAt);
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(4, finding.Periods.Count);
        Assert.Equal(7, finding.CoveredNights);
    }

    [PgmqFact]
    public async Task Night_gap_losing_two_nights_does_not_make_earlier_healthy_nights_a_recovery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        var detector = NewNightGapDetector(database, new FixedAssessmentClock(now));
        await detector.CheckAsync(now, token);
        await using var db = database.CreateDbContext();
        var missing = scene.SilentStarts.Take(14).ToArray();
        await db
            .ObserverTrafficHours.Where(h => missing.Contains(h.Start))
            .ExecuteDeleteAsync(token);
        await detector.CheckAsync(now + Duration.FromMinutes(10), token);
        var finding = await db.NightGapFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(7, finding.CoveredNights);
        Assert.Equal(4, finding.Periods.Count);
    }

    [PgmqFact]
    public async Task Night_gap_recovers_when_the_pattern_stops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.True((await db.NightGapFindings.SingleAsync(token)).Open);
        }

        // Forwarding and adverts return for every night that used to be silent. With a
        // complete covered week the pattern no longer qualifies and the occurrence
        // closes on affirmative evidence.
        await FillNightGapSilenceAsync(database, scene, token);
        var later = now + Duration.FromMinutes(10);
        await NewNightGapDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.NightGapFindings.SingleAsync(token);
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.False(finding.CoverageUnknown);
        // The confirmed pattern stays as history after recovery.
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(4, finding.Periods.Count);
        Assert.All(finding.Periods, period => Assert.Equal(22, period.SilentFrom.InUtc().Hour));
        Assert.Equal(7, finding.CoveredNights);
    }

    [PgmqFact]
    public async Task Night_gap_requires_every_observed_night_hour()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: true
        );
        // The return hour is missing its summary on every affected night. The silence
        // cannot be bridged to the next observed hour, so no night proves the gap.
        var returnHours = NightGapReturnHours(now, [0, 1, 2, 3]);
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => returnHours.Contains(row.Start))
                .ExecuteDeleteAsync(token);
        }

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_counts_verified_first_hop_adverts_as_activity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: true
        );
        // The repeater still advertises through the night, seen as a verified first
        // hop. Only a direct advert names a listener, but both prove repeater activity.
        await AddNightGapFirstHopAdvertsAsync(database, scene, token);

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_ignores_one_off_and_unrelated_listeners()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        // The usual listener stops reporting during every silent span. A one-off
        // listener that heard the repeater once and an unrelated global listener both
        // keep full summaries; neither may stand in for the usual coverage.
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => scene.SilentStarts.Contains(row.Start))
                .ExecuteDeleteAsync(token);
        }
        await AddNightGapMaskingListenersAsync(database, scene, now, token);

        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.NightGapFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Night_gap_partial_listener_coverage_cannot_recover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: true
        );
        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        // The overnight silence returns to activity, but only six of sixteen night
        // hours still have a listener summary. Partial coverage proves neither the
        // silence nor the recovery.
        await FillNightGapSilenceAsync(database, scene, token);
        var partial = NightGapPartialHours(scene);
        await using (var db = database.CreateDbContext())
        {
            await db
                .ObserverTrafficHours.Where(row => partial.Contains(row.Start))
                .ExecuteDeleteAsync(token);
        }
        var later = now + Duration.FromMinutes(10);
        await NewNightGapDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.NightGapFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(4, finding.Periods.Count);
    }

    [PgmqFact]
    public async Task Night_gap_does_not_recover_without_repeater_activity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        // Listeners keep reporting and the listener association survives, but the
        // repeater carries nothing all night. Silence is never a recovery.
        await ClearNightGapRepeaterActivityAsync(database, scene, token);
        var later = now + Duration.FromMinutes(10);
        await NewNightGapDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.NightGapFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(4, finding.AffectedNights);
        Assert.Equal(4, finding.Periods.Count);
    }

    [PgmqFact]
    public async Task Night_gap_return_requires_completed_policy_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: false
        );
        await NewNightGapDetector(database, new FixedAssessmentClock(now)).CheckAsync(now, token);

        // Activity returns, but those hours were summarised under a different prefix
        // policy. They cannot count as normal overnight activity or as coverage.
        await FillNightGapSilenceAsync(database, scene, token);
        await using (var db = database.CreateDbContext())
        {
            await db
                .TrafficHours.Where(row => scene.SilentStarts.Contains(row.Start))
                .ExecuteUpdateAsync(
                    update =>
                        update.SetProperty(
                            row => row.MinimumHopPrefixBytes,
                            database.Policy.MinimumBytes + 1
                        ),
                    token
                );
        }
        var later = now + Duration.FromMinutes(10);
        await NewNightGapDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.NightGapFindings.SingleAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(4, finding.Periods.Count);
    }

    // The parent workflow uses this helper to seed one recurring gap and then runs the
    // real detector itself.
    private static async Task<Guid> SeedNightGapSmokeAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token
    )
    {
        var scene = await SeedNightGapSceneAsync(
            database,
            now,
            token,
            [0, 1, 2, 3],
            positioned: true
        );
        return scene.NodeId;
    }

    private static NightGapManager NewNightGapDetector(
        TestDatabase database,
        IClock clock,
        HopPrefixPolicy? policy = null
    ) => new(database, clock, policy ?? database.Policy);

    private record NightGapScene(
        Guid NodeId,
        Guid ObserverId,
        Instant From,
        Instant To,
        Instant[] SilentStarts
    );

    private const string NightGapObserverTotals = "{\"Receptions\":5,\"NonAdvertPayloads\":1}";

    private static async Task<NightGapScene> SeedNightGapSceneAsync(
        TestDatabase database,
        Instant now,
        CancellationToken token,
        int[] silentNights,
        bool positioned,
        int advertPeriodHours = 3,
        bool daytimeForwarding = false
    )
    {
        var date = now.InUtc().Date;
        var silentStarts = silentNights
            .SelectMany(index =>
            {
                var sunriseDate = date.PlusDays(-index);
                var evening = sunriseDate.PlusDays(-1);
                return Enumerable.Range(0, 7).Select(hour => AtUtc(evening, 22 + hour));
            })
            .ToArray();
        var silentSet = silentStarts.ToHashSet();
        var from = HistoryRetention.Hour(now - Duration.FromDays(9));
        var to = HistoryRetention.Hour(now) + Duration.FromHours(1);
        var nodeId = Guid.CreateVersion7();
        var observerId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = nodeId,
                PublicKey = NightGapPublicKey(0x11, 0x21),
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
                AdvertMetadataTimestamp = (now - Duration.FromHours(1)).ToUnixTimeSeconds(),
                Location = positioned ? NightGapPoint(25.2797, 54.6872) : null,
            }
        );
        db.Observers.Add(
            new StoredObserver
            {
                Id = observerId,
                PublicKey = NightGapPublicKey(0x44, 0x54),
                StatusIntervalSeconds = 60,
                LastStatusArrival = now - Duration.FromSeconds(30),
                LastStatusAt = now - Duration.FromSeconds(30),
                OnlineSince = now - Duration.FromHours(1),
            }
        );
        var offset = 0L;
        for (var start = from; start < to; start += Duration.FromHours(1))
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
            db.ObserverTrafficHours.Add(
                new ObserverTrafficHour
                {
                    Start = start,
                    ObserverId = observerId,
                    Totals = NightGapObserverTotals,
                }
            );
            if (
                !silentSet.Contains(start)
                && (!daytimeForwarding || start.InUtc().Hour is >= 7 and < 19)
            )
            {
                db.RelayTrafficHours.Add(
                    new RelayTrafficHour
                    {
                        Start = start,
                        NodeId = nodeId,
                        NonAdvertPayloads = 5,
                    }
                );
            }
            if (!silentSet.Contains(start) && offset % advertPeriodHours == 0)
            {
                db.LinkTrafficHours.Add(
                    new LinkTrafficHour
                    {
                        Id = Guid.CreateVersion7(),
                        Start = start,
                        FromNodeId = nodeId,
                        Evidence = LinkEvidenceKind.DirectAdvert,
                        ListenerId = observerId,
                        FirstAt = start + Duration.FromMinutes(5),
                        LastAt = start + Duration.FromMinutes(6),
                        Receptions = 2,
                    }
                );
            }
            offset++;
        }
        await db.SaveChangesAsync(token);
        return new(nodeId, observerId, from, to, silentStarts);
    }

    private static async Task FillNightGapSilenceAsync(
        TestDatabase database,
        NightGapScene scene,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        foreach (var start in scene.SilentStarts)
        {
            db.RelayTrafficHours.Add(
                new RelayTrafficHour
                {
                    Start = start,
                    NodeId = scene.NodeId,
                    NonAdvertPayloads = 5,
                }
            );
            db.LinkTrafficHours.Add(
                new LinkTrafficHour
                {
                    Id = Guid.CreateVersion7(),
                    Start = start,
                    FromNodeId = scene.NodeId,
                    Evidence = LinkEvidenceKind.DirectAdvert,
                    ListenerId = scene.ObserverId,
                    FirstAt = start + Duration.FromMinutes(5),
                    LastAt = start + Duration.FromMinutes(6),
                    Receptions = 2,
                }
            );
        }
        await db.SaveChangesAsync(token);
    }

    private static async Task AddNightGapFirstHopAdvertsAsync(
        TestDatabase database,
        NightGapScene scene,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        foreach (var start in scene.SilentStarts)
        {
            db.LinkTrafficHours.Add(
                new LinkTrafficHour
                {
                    Id = Guid.CreateVersion7(),
                    Start = start,
                    FromNodeId = scene.NodeId,
                    Evidence = LinkEvidenceKind.AdvertFirstHop,
                    FirstHopPrefix = [0x11, 0x21],
                    FirstAt = start + Duration.FromMinutes(5),
                    LastAt = start + Duration.FromMinutes(6),
                    Receptions = 2,
                }
            );
        }
        await db.SaveChangesAsync(token);
    }

    private static async Task AddNightGapMaskingListenersAsync(
        TestDatabase database,
        NightGapScene scene,
        Instant now,
        CancellationToken token
    )
    {
        var oneOffId = Guid.CreateVersion7();
        var globalId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        db.Observers.Add(NightGapObserver(oneOffId, NightGapPublicKey(0x66, 0x76), now));
        db.Observers.Add(NightGapObserver(globalId, NightGapPublicKey(0x77, 0x87), now));
        foreach (var start in scene.SilentStarts)
        {
            db.ObserverTrafficHours.Add(
                new ObserverTrafficHour
                {
                    Start = start,
                    ObserverId = oneOffId,
                    Totals = NightGapObserverTotals,
                }
            );
            db.ObserverTrafficHours.Add(
                new ObserverTrafficHour
                {
                    Start = start,
                    ObserverId = globalId,
                    Totals = NightGapObserverTotals,
                }
            );
        }
        // This listener heard the repeater once, on a single date. It is not a usual
        // listener even though its summaries cover the outage.
        var hearing = AtUtc(scene.From.InUtc().Date.PlusDays(4), 18);
        db.LinkTrafficHours.Add(
            new LinkTrafficHour
            {
                Id = Guid.CreateVersion7(),
                Start = hearing,
                FromNodeId = scene.NodeId,
                Evidence = LinkEvidenceKind.DirectAdvert,
                ListenerId = oneOffId,
                FirstAt = hearing + Duration.FromMinutes(5),
                LastAt = hearing + Duration.FromMinutes(6),
                Receptions = 2,
            }
        );
        await db.SaveChangesAsync(token);
    }

    private static async Task ClearNightGapRepeaterActivityAsync(
        TestDatabase database,
        NightGapScene scene,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await db
            .RelayTrafficHours.Where(row => row.NodeId == scene.NodeId)
            .ExecuteDeleteAsync(token);
        await db
            .LinkTrafficHours.Where(row => row.FromNodeId == scene.NodeId)
            .ExecuteDeleteAsync(token);
        // Keep the usual listener association on two separate dates while the repeater
        // carries nothing. Listeners alone must not affirm a recovery.
        var date = scene.From.InUtc().Date.PlusDays(4);
        foreach (var start in new[] { AtUtc(date, 12), AtUtc(date.PlusDays(1), 12) })
        {
            db.LinkTrafficHours.Add(
                new LinkTrafficHour
                {
                    Id = Guid.CreateVersion7(),
                    Start = start,
                    FromNodeId = scene.NodeId,
                    Evidence = LinkEvidenceKind.DirectAdvert,
                    ListenerId = scene.ObserverId,
                    FirstAt = start + Duration.FromMinutes(5),
                    LastAt = start + Duration.FromMinutes(6),
                    Receptions = 2,
                }
            );
        }
        await db.SaveChangesAsync(token);
    }

    private static Instant[] NightGapReturnHours(Instant now, int[] silentNights)
    {
        var date = now.InUtc().Date;
        return [.. silentNights.Select(index => AtUtc(date.PlusDays(-index), 5))];
    }

    // A positioned solar night is about sixteen hours. Dropping 20:00 to 05:00 leaves
    // only six observed night hours, which is not enough to prove anything.
    private static Instant[] NightGapPartialHours(NightGapScene scene)
    {
        var hours = new List<Instant>();
        for (var start = scene.From; start < scene.To; start += Duration.FromHours(1))
        {
            if (start.InUtc().Hour is >= 20 or < 6)
            {
                hours.Add(start);
            }
        }
        return [.. hours];
    }

    private static StoredObserver NightGapObserver(Guid id, byte[] publicKey, Instant now) =>
        new()
        {
            Id = id,
            PublicKey = publicKey,
            StatusIntervalSeconds = 60,
            LastStatusArrival = now - Duration.FromSeconds(30),
            LastStatusAt = now - Duration.FromSeconds(30),
            OnlineSince = now - Duration.FromHours(1),
        };

    private static Instant[] NightGapNightHours(NightGapScene scene)
    {
        var hours = new List<Instant>();
        for (var start = scene.From; start < scene.To; start += Duration.FromHours(1))
        {
            if (start.InUtc().Hour is >= 22 or < 5)
            {
                hours.Add(start);
            }
        }
        return [.. hours];
    }

    private static Instant AtUtc(LocalDate date, int hour) =>
        Instant.FromUtc(date.Year, date.Month, date.Day, 0, 0) + Duration.FromHours(hour);

    private static Point NightGapPoint(double longitude, double latitude) =>
        new(longitude, latitude) { SRID = 4326 };

    private static byte[] NightGapPublicKey(byte first, byte second) =>
        [first, second, .. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray()[..14]];
}
