using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Observers;
using Pulsas.TrafficGenerator;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [Fact]
    public void Observer_report_findings_keep_one_open_occurrence_and_cascade_with_the_observer()
    {
        using var db = new TrackingDbContext(
            TrackingDatabase
                .Configure(
                    new DbContextOptionsBuilder<TrackingDbContext>(),
                    "Host=127.0.0.1;Port=1;Database=model_only;Username=model_only"
                )
                .Options
        );
        var entity = db.Model.FindEntityType(typeof(ObserverReportFinding))!;
        Assert.Equal("observer_report_findings", entity.GetTableName());
        var foreignKey = Assert.Single(entity.GetForeignKeys());
        Assert.Equal(typeof(StoredObserver), foreignKey.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Cascade, foreignKey.DeleteBehavior);
        var open = Assert.Single(entity.GetIndexes(), index =>
            index.GetDatabaseName() == "ux_observer_report_findings_open"
        );
        Assert.True(open.IsUnique);
        Assert.Null(open.GetFilter());
        Assert.Equal(
            ["ObserverId", "Open"],
            open.Properties.Select(property => property.Name).ToArray()
        );
        Assert.True(
            entity.FindProperty(nameof(ObserverReportFinding.CheckedAt))!.IsConcurrencyToken
        );
        Assert.True(entity.FindProperty(nameof(ObserverReportFinding.Open))!.IsNullable);
    }

    [PgmqFact]
    public async Task Observer_report_missing_feed_opens_one_warning_with_recorded_arrival_and_cadence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 1, now.AddMinutes(-minute), token);
        }

        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        var finding = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(await ObserverIdAsync(database, observer, token), finding.ObserverId);
        Assert.Equal(ObserverReportAssessment.FeedMissing, finding.Assessment);
        Assert.Equal(NetworkHealthSeverity.Warning, finding.Severity);
        Assert.Equal(["TST"], finding.RegionCodes);
        Assert.Equal(60L, finding.ExpectedStatusSeconds);
        Assert.Equal(60L, finding.ExpectedPacketSeconds);
        Assert.Equal(Stamp(now.AddMinutes(-6)), finding.LastStatusArrival);
        Assert.Equal(Stamp(now.AddMinutes(-12)), finding.LastPacketArrival);
        Assert.Equal(Stamp(now), finding.DetectedAt);
        Assert.Equal(Stamp(now), finding.CheckedAt);
        Assert.Null(finding.RecoveredAt);
        Assert.True(finding.Open == true);
    }

    [PgmqFact]
    public async Task Observer_report_continued_packets_report_a_missing_status_not_a_missing_observer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 5; minute >= 2; minute--)
        {
            await PacketAsync(database, observer, 2, now.AddMinutes(-minute), token);
        }

        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        var finding = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.StatusMissing, finding.Assessment);
        Assert.Equal(NetworkHealthSeverity.Warning, finding.Severity);
        Assert.Equal(60L, finding.ExpectedStatusSeconds);
        Assert.Equal(60L, finding.ExpectedPacketSeconds);
        Assert.Equal(Stamp(now.AddMinutes(-6)), finding.LastStatusArrival);
        Assert.Equal(Stamp(now.AddMinutes(-2)), finding.LastPacketArrival);
    }

    [PgmqFact]
    public async Task Observer_report_feeds_that_stop_together_are_uncertain_while_a_healthy_feed_stays_out()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var first = AdvertSigningKey.Generate();
        using var second = AdvertSigningKey.Generate();
        using var healthy = AdvertSigningKey.Generate();
        foreach (var observer in new[] { first, second })
        {
            for (var minute = 9; minute >= 6; minute--)
            {
                await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
            }
            for (var minute = 15; minute >= 12; minute--)
            {
                await PacketAsync(database, observer, 3, now.AddMinutes(-minute), token);
            }
        }
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, healthy, Stamp(now.AddMinutes(-minute)), token);
        }
        await StatusAsync(database, healthy, Stamp(now.AddSeconds(-10)), token);

        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        var silent = await FindingsAsync(database, token);
        Assert.Equal(2, silent.Length);
        Assert.All(silent, finding =>
        {
            Assert.Equal(ObserverReportAssessment.CoverageUncertain, finding.Assessment);
            Assert.Equal(NetworkHealthSeverity.Observation, finding.Severity);
        });
        var healthyId = await ObserverIdAsync(database, healthy, token);
        Assert.DoesNotContain(silent, finding => finding.ObserverId == healthyId);

        await CheckAsync(database, Stamp(now.AddSeconds(1)), ingestionFailed: true, token, "TST");

        var failures = await FindingsAsync(database, token);
        Assert.Equal(2, failures.Length);
        Assert.All(failures, finding =>
        {
            Assert.Equal(ObserverReportAssessment.IngestionFailure, finding.Assessment);
            Assert.Equal(NetworkHealthSeverity.Warning, finding.Severity);
            Assert.Equal(["TST"], finding.RegionCodes);
        });
        Assert.DoesNotContain(failures, finding => finding.ObserverId == healthyId);
    }

    [PgmqFact]
    public async Task Observer_report_recovery_needs_two_timely_arrivals_and_recurrence_opens_a_new_occurrence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 4, now.AddMinutes(-minute), token);
        }
        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(1)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(1)), ingestionFailed: false, token);

        var pending = Assert.Single(await FindingsAsync(database, token));
        Assert.True(pending.Open == true);
        Assert.Null(pending.RecoveredAt);
        Assert.Equal(Stamp(now.AddMinutes(1)), pending.LastStatusArrival);

        await CheckAsync(database, Stamp(now.AddMinutes(2)), ingestionFailed: false, token);

        var repeated = Assert.Single(await FindingsAsync(database, token));
        Assert.True(repeated.Open == true);
        Assert.Null(repeated.RecoveredAt);
        Assert.Equal(Stamp(now.AddMinutes(1)), repeated.LastStatusArrival);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(3)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(4)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(4)), ingestionFailed: false, token);

        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(4)), recovered.RecoveredAt);

        var recurrence = Stamp(now.AddMinutes(20));
        await CheckAsync(database, recurrence, ingestionFailed: false, token);
        await CheckAsync(database, recurrence + Duration.FromSeconds(10), false, token);

        var rows = await FindingsAsync(database, token);
        Assert.Equal(2, rows.Length);
        Assert.Equal(Stamp(now.AddMinutes(4)), rows[0].RecoveredAt);
        Assert.True(rows[1].Open == true);
        Assert.Equal(recurrence, rows[1].DetectedAt);
        Assert.Equal(recurrence + Duration.FromSeconds(10), rows[1].CheckedAt);
    }

    [PgmqFact]
    public async Task Observer_report_packet_only_observer_opens_a_missing_feed_and_recovers_through_packets()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 5, now.AddMinutes(-minute), token);
        }

        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        var opened = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.FeedMissing, opened.Assessment);
        Assert.Equal(NetworkHealthSeverity.Warning, opened.Severity);
        Assert.Null(opened.LastStatusArrival);
        Assert.Equal(Stamp(now.AddMinutes(-12)), opened.LastPacketArrival);
        Assert.Null(opened.ExpectedStatusSeconds);
        Assert.Equal(60L, opened.ExpectedPacketSeconds);

        await PacketAsync(database, observer, 5, now.AddMinutes(1), token);
        await CheckAsync(database, Stamp(now.AddMinutes(1)), ingestionFailed: false, token);

        var pending = Assert.Single(await FindingsAsync(database, token));
        Assert.True(pending.Open == true);
        Assert.Equal(Stamp(now.AddMinutes(1)), pending.LastPacketArrival);

        await PacketAsync(database, observer, 5, now.AddMinutes(2), token);
        await CheckAsync(database, Stamp(now.AddMinutes(2)), ingestionFailed: false, token);

        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(2)), recovered.RecoveredAt);
    }

    [PgmqFact]
    public async Task Observer_report_isolated_arrivals_separated_by_an_outage_do_not_recover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 7, now.AddMinutes(-minute), token);
        }
        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(1)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(31)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(31)), ingestionFailed: false, token);

        var finding = Assert.Single(await FindingsAsync(database, token));
        Assert.True(finding.Open == true);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(Stamp(now.AddMinutes(31)), finding.LastStatusArrival);
    }

    [PgmqFact]
    public async Task Observer_report_one_status_observer_uses_the_packet_baseline_and_recovers_through_packets()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        // A migrated or new observer has one status report, so no cadence yet.
        await StatusAsync(database, observer, Stamp(now.AddMinutes(-10)), token);
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 8, now.AddMinutes(-minute), token);
        }

        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);

        var opened = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.FeedMissing, opened.Assessment);
        Assert.Null(opened.LastStatusArrival);
        Assert.Null(opened.ExpectedStatusSeconds);
        Assert.Equal(60L, opened.ExpectedPacketSeconds);

        await PacketAsync(database, observer, 8, now.AddMinutes(1), token);
        await CheckAsync(database, Stamp(now.AddMinutes(1)), ingestionFailed: false, token);
        var pending = Assert.Single(await FindingsAsync(database, token));
        Assert.True(pending.Open == true);

        await PacketAsync(database, observer, 8, now.AddMinutes(2), token);
        await CheckAsync(database, Stamp(now.AddMinutes(2)), ingestionFailed: false, token);
        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(2)), recovered.RecoveredAt);
    }

    [PgmqFact]
    public async Task Observer_report_failure_does_not_override_continued_packets_unrelated_gaps_or_other_regions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-45));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var continued = AdvertSigningKey.Generate();
        using var unrelated = AdvertSigningKey.Generate();
        using var older = AdvertSigningKey.Generate();
        foreach (var observer in new[] { continued, unrelated, older })
        {
            for (var minute = 9; minute >= 6; minute--)
            {
                await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
            }
        }
        for (var minute = 5; minute >= 2; minute--)
        {
            await PacketAsync(database, continued, 9, now.AddMinutes(-minute), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, unrelated, 9, now.AddMinutes(-minute), token);
        }
        for (var minute = 30; minute >= 27; minute--)
        {
            await PacketAsync(database, older, 9, now.AddMinutes(-minute), token);
        }

        await CheckSinceAsync(database, Stamp(now), Stamp(now.AddMinutes(-1)), token, "TST");

        var findings = await FindingsAsync(database, token);
        Assert.Equal(3, findings.Length);
        var continuedId = await ObserverIdAsync(database, continued, token);
        var unrelatedId = await ObserverIdAsync(database, unrelated, token);
        var olderId = await ObserverIdAsync(database, older, token);
        Assert.Equal(
            ObserverReportAssessment.StatusMissing,
            Assert.Single(findings, finding => finding.ObserverId == continuedId).Assessment
        );
        Assert.Equal(
            ObserverReportAssessment.FeedMissing,
            Assert.Single(findings, finding => finding.ObserverId == unrelatedId).Assessment
        );
        Assert.Equal(
            ObserverReportAssessment.FeedMissing,
            Assert.Single(findings, finding => finding.ObserverId == olderId).Assessment
        );

        // A region the consumer does not serve must not be attributed to its failure.
        using var outside = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, outside, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 45; minute >= 42; minute--)
        {
            await PacketAsync(database, outside, 9, now.AddMinutes(-minute), token);
        }
        await CheckSinceAsync(database, Stamp(now), Stamp(now.AddMinutes(-1)), token, "PLQ");

        var outsideId = await ObserverIdAsync(database, outside, token);
        var outsideFinding = Assert.Single(await FindingsAsync(database, token), finding =>
            finding.ObserverId == outsideId
        );
        Assert.Equal(ObserverReportAssessment.FeedMissing, outsideFinding.Assessment);
    }

    [PgmqFact]
    public async Task Observer_report_confirmed_ingestion_failure_survives_reconnection_until_two_timely_reports()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 10, now.AddMinutes(-minute), token);
        }

        await CheckSinceAsync(database, Stamp(now), null, token, "TST");
        var confirmed = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.IngestionFailure, confirmed.Assessment);
        Assert.True(confirmed.Open == true);

        await CheckAsync(database, Stamp(now.AddSeconds(1)), ingestionFailed: false, token);
        var reconnected = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.IngestionFailure, reconnected.Assessment);
        Assert.True(reconnected.Open == true);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(1)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(1)), ingestionFailed: false, token);
        var first = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.IngestionFailure, first.Assessment);
        Assert.True(first.Open == true);
        Assert.Equal(Stamp(now.AddMinutes(1)), first.LastStatusArrival);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(3)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(4)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(4)), ingestionFailed: false, token);

        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(4)), recovered.RecoveredAt);
    }

    [PgmqFact]
    public async Task Observer_report_resumed_packets_reclassify_a_confirmed_ingestion_failure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 11, now.AddMinutes(-minute), token);
        }

        await CheckAsync(database, Stamp(now), ingestionFailed: true, token, "TST");
        var confirmed = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.IngestionFailure, confirmed.Assessment);

        // Packets reach us again after the detection, so the path carries this
        // observer and only the status feed is late. That holds whether or not the
        // failed Worker still reports the failure.
        await PacketAsync(database, observer, 11, now.AddMinutes(1), token);
        await PacketAsync(database, observer, 11, now.AddMinutes(2), token);
        foreach (var failed in new[] { true, false })
        {
            await CheckAsync(
                database,
                Stamp(now.AddMinutes(2)),
                ingestionFailed: failed,
                token,
                "TST"
            );
            var resumed = Assert.Single(await FindingsAsync(database, token));
            Assert.Equal(ObserverReportAssessment.StatusMissing, resumed.Assessment);
            Assert.True(resumed.Open == true);
            Assert.Equal(Stamp(now.AddMinutes(-6)), resumed.LastStatusArrival);
            Assert.Equal(Stamp(now.AddMinutes(2)), resumed.LastPacketArrival);
        }

        await StatusAsync(database, observer, Stamp(now.AddMinutes(3)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(4)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(4)), ingestionFailed: false, token);

        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(4)), recovered.RecoveredAt);
    }

    [PgmqFact]
    public async Task Observer_report_outage_gaps_do_not_retrain_the_status_cadence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-75));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 12, now.AddMinutes(-minute), token);
        }
        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);
        var opened = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.FeedMissing, opened.Assessment);
        Assert.Equal(60L, opened.ExpectedStatusSeconds);

        // Two 30-minute gaps look similar to each other, but they are outages. They
        // must not reset the established 60s baseline nor count as a timely recovery.
        await StatusAsync(database, observer, Stamp(now.AddMinutes(30)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(60)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(60)), ingestionFailed: false, token);

        var stillOpen = Assert.Single(await FindingsAsync(database, token));
        Assert.True(stillOpen.Open == true);
        Assert.Null(stillOpen.RecoveredAt);
        Assert.Equal(60L, stillOpen.ExpectedStatusSeconds);
        Assert.Equal(Stamp(now.AddMinutes(60)), stillOpen.LastStatusArrival);

        await StatusAsync(database, observer, Stamp(now.AddMinutes(61)), token);
        await CheckAsync(database, Stamp(now.AddMinutes(61)), ingestionFailed: false, token);

        var recovered = Assert.Single(await FindingsAsync(database, token));
        Assert.Null(recovered.Open);
        Assert.Equal(Stamp(now.AddMinutes(61)), recovered.RecoveredAt);
    }

    [PgmqFact]
    public async Task Observer_report_timely_arrivals_before_a_new_silence_close_and_open_a_new_occurrence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-30));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 13, now.AddMinutes(-minute), token);
        }
        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);
        var opened = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(ObserverReportAssessment.FeedMissing, opened.Assessment);

        // Two timely reports end the occurrence, and the silence after them is a new
        // one even though no check observed the recovery itself.
        await StatusAsync(database, observer, Stamp(now.AddMinutes(1)), token);
        await StatusAsync(database, observer, Stamp(now.AddMinutes(2)), token);
        await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(_ =>
                    CheckAsync(database, Stamp(now.AddMinutes(10)), ingestionFailed: false, token)
                )
        );

        var rows = await FindingsAsync(database, token);
        Assert.Equal(2, rows.Length);
        Assert.Null(rows[0].Open);
        Assert.Equal(Stamp(now.AddMinutes(10)), rows[0].RecoveredAt);
        Assert.Equal(rows[0].RecoveredAt, rows[0].CheckedAt);
        Assert.True(rows[1].Open == true);
        Assert.Equal(Stamp(now.AddMinutes(10)), rows[1].DetectedAt);
        Assert.Equal(Stamp(now.AddMinutes(2)), rows[1].LastStatusArrival);
    }

    [PgmqFact]
    public async Task Observer_report_moderation_skips_the_observer_and_deletion_preview_counts_its_findings()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var now = Microseconds(DateTimeOffset.UtcNow.AddMinutes(-15));
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        for (var minute = 9; minute >= 6; minute--)
        {
            await StatusAsync(database, observer, Stamp(now.AddMinutes(-minute)), token);
        }
        for (var minute = 15; minute >= 12; minute--)
        {
            await PacketAsync(database, observer, 6, now.AddMinutes(-minute), token);
        }
        await CheckAsync(database, Stamp(now), ingestionFailed: false, token);
        var opened = Assert.Single(await FindingsAsync(database, token));

        await using (var db = database.CreateDbContext())
        {
            db.IdentityPolicies.Add(
                new IdentityPolicy
                {
                    PublicKey = Convert.FromHexString(PublicKey(observer)),
                    Excluded = true,
                }
            );
            await db.SaveChangesAsync(token);
        }
        await CheckAsync(database, Stamp(now.AddMinutes(1)), ingestionFailed: false, token);

        var moderated = Assert.Single(await FindingsAsync(database, token));
        Assert.Equal(opened.CheckedAt, moderated.CheckedAt);
        Assert.True(moderated.Open == true);

        var preview = (
            await Deletions(database, Stamp(now))
                .DeleteAsync(new(PublicKey(observer), false, Option<string>.None), token)
        ).Match(
            left: refused => throw new InvalidOperationException(refused.Reason),
            right: report => report
        );
        Assert.Equal(1, preview.Findings);
        Assert.False(preview.Applied);
        Assert.Contains("Findings = 1", preview.ToString());

        var applied = (
            await Deletions(database, Stamp(now))
                .DeleteAsync(new(PublicKey(observer), false, Option.Some(preview.Preview)), token)
        ).Match(
            left: refused => throw new InvalidOperationException(refused.Reason),
            right: report => report
        );
        Assert.True(applied.Applied);
        await using var check = database.CreateDbContext();
        Assert.False(await check.ObserverReportFindings.AnyAsync(token));
        Assert.False(
            await check.Observers.AnyAsync(
                row => row.PublicKey == Convert.FromHexString(PublicKey(observer)),
                token
            )
        );
    }

    private static DateTimeOffset Microseconds(DateTimeOffset value) =>
        value.AddTicks(-(value.Ticks % TimeSpan.TicksPerMicrosecond));

    private static Instant Stamp(DateTimeOffset value) =>
        NodaTime.Instant.FromDateTimeOffset(value);

    private static string PublicKey(AdvertSigningKey observer) =>
        Convert.ToHexStringLower(observer.PublicKey.AsSpan());

    private static async Task StatusAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        Instant at,
        CancellationToken token
    )
    {
        var key = PublicKey(observer);
        var timestamp = at.ToDateTimeOffset();
        await using var db = database.CreateDbContext();
        var result = await new ObserverStatusManager(
            db,
            new FixedAssessmentClock(at)
        ).RecordStatusAsync(
            new(
                [.. ObserverReports.Status(new(key, "synthetic"), "online", timestamp)],
                new("mqtt", "TST", key, timestamp)
            ),
            token
        );
        Assert.True(result.Match(left: _ => false, right: _ => true));
    }

    private static Task PacketAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        byte value,
        DateTimeOffset at,
        CancellationToken token
    ) =>
        ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [value])),
            at,
            token
        );

    private static Task CheckAsync(
        TestDatabase db,
        Instant now,
        bool ingestionFailed,
        CancellationToken token,
        params string[] regions
    ) =>
        new ObserverReportManager(db, new FixedAssessmentClock(now)).CheckAsync(
            new(now, ingestionFailed, [.. regions]),
            token
        );

    private static Task CheckSinceAsync(
        TestDatabase db,
        Instant now,
        Instant? failedSince,
        CancellationToken token,
        params string[] regions
    ) =>
        new ObserverReportManager(db, new FixedAssessmentClock(now)).CheckAsync(
            new(now, true, [.. regions], failedSince),
            token
        );

    private static async Task<Guid> ObserverIdAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        CancellationToken token
    )
    {
        var key = Convert.FromHexString(PublicKey(observer));
        await using var db = database.CreateDbContext();
        return await db
            .Observers.Where(row => row.PublicKey == key)
            .Select(row => row.Id)
            .SingleAsync(token);
    }

    private static async Task<ObserverReportFinding[]> FindingsAsync(
        TestDatabase database,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ObserverReportFindings.AsNoTracking()
            .OrderBy(finding => finding.DetectedAt)
            .ToArrayAsync(token);
    }
}
