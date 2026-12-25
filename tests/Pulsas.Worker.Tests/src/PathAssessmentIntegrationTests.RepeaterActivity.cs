using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Nodes;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Repeater_activity_keeps_a_stale_advert_quiet_while_forwarding_continues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        // The observer is also an advertised repeater, but an observer identity is not
        // credited with repeater activity.
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(observer, at), at, token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var forwarded = await ReceiveAndProcessAsync(
            database,
            observer,
            ForwardedFlood(repeater),
            at.AddDays(2).AddHours(12),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddDays(3));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await using (var assert = database.CreateDbContext())
        {
            // The forwarding is strongly attributed, so this is not a trivially quiet node.
            Assert.True(
                await assert.ResolvedHops.AnyAsync(
                    hop => hop.ReceptionId == forwarded && hop.NodeId == nodeId,
                    token
                )
            );
        }

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(
            await db
                .RepeaterActivityFindings.Where(finding => finding.NodeId == nodeId)
                .ToArrayAsync(token)
        );
        // Reading forwarding must never move the signed advert time.
        Assert.Equal(
            at.ToUnixTimeSeconds(),
            await db
                .MeshNodes.Where(node => node.Id == nodeId)
                .Select(node => node.AdvertMetadataTimestamp)
                .SingleAsync(token)
        );
    }

    [PgmqFact]
    public async Task Repeater_activity_warns_after_prolonged_silence_with_reporting_observers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(Instant.FromDateTimeOffset(at), finding.LastAdvert);
        Assert.Null(finding.LastForwarding);
        Assert.Equal((long)Duration.FromHours(50).TotalSeconds, finding.LimitSeconds);
        Assert.Equal(2, finding.MinimumHopPrefixBytes);
        Assert.Equal(1, finding.UsualObservers);
        Assert.Equal(1, finding.ReportingObservers);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(now, finding.CheckedAt);

        // A repeated check refreshes the same occurrence instead of opening another.
        var later = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = later })
            .CheckAsync(later, token);
        var refreshed = Assert.Single(
            await db
                .RepeaterActivityFindings.AsNoTracking()
                .Where(row => row.NodeId == nodeId)
                .ToArrayAsync(token)
        );
        Assert.Equal(later, refreshed.CheckedAt);
    }

    [PgmqFact]
    public async Task Repeater_activity_coverage_gap_is_unknown_and_forwarding_recovers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // The station that normally hears the repeater stopped reporting: the silence
        // is unknown, not evidence that the repeater lost power.
        var gap = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, gap, false, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = gap })
            .CheckAsync(gap, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(0, finding.ReportingObservers);
            Assert.Equal(1, finding.UsualObservers);
            Assert.Equal(gap, finding.CheckedAt);
        }

        // A directly observed forward settles the question even while the listener is
        // still offline.
        var recoveredAt = gap + Duration.FromHours(1);
        var forwarded = await ReceiveAndProcessAsync(
            database,
            observer,
            ForwardedFlood(repeater),
            recoveredAt.ToDateTimeOffset(),
            token
        );
        await RepeaterActivityDetector(database, new LifecycleClock { Now = recoveredAt })
            .CheckAsync(recoveredAt, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.True(
                await db.ResolvedHops.AnyAsync(
                    hop => hop.ReceptionId == forwarded && hop.NodeId == nodeId,
                    token
                )
            );
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.Null(finding.Open);
            Assert.False(finding.CoverageUnknown);
            Assert.Equal(recoveredAt, finding.RecoveredAt);
            Assert.Equal(recoveredAt, finding.LastForwarding);
        }
    }

    [PgmqFact]
    public async Task Repeater_activity_open_listener_feed_issue_marks_coverage_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // The listener's status is still current, but its own feed is a confirmed
        // problem, so its silence cannot confirm anything about the repeater.
        var gap = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, gap, true, token);
        await using (var db = database.CreateDbContext())
        {
            var observerId = await db
                .Observers.Where(row => row.PublicKey == observer.PublicKey.ToArray())
                .Select(row => row.Id)
                .SingleAsync(token);
            db.ObserverReportFindings.Add(
                new ObserverReportFinding
                {
                    Id = Guid.CreateVersion7(),
                    ObserverId = observerId,
                    RegionCodes = [],
                    Assessment = ObserverReportAssessment.FeedMissing,
                    Severity = NetworkHealthSeverity.Warning,
                    DetectedAt = gap,
                    CheckedAt = gap,
                    Open = true,
                }
            );
            await db.SaveChangesAsync(token);
        }
        await RepeaterActivityDetector(database, new LifecycleClock { Now = gap })
            .CheckAsync(gap, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(0, finding.ReportingObservers);
        Assert.Equal(1, finding.UsualObservers);
        Assert.Equal(gap, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Repeater_activity_requires_a_listener_that_is_not_explicitly_offline()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // A current arrival cannot stand in for coverage when the station said offline.
        var gap = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, gap, true, token);
        await using (var db = database.CreateDbContext())
        {
            var row = await db.Observers.SingleAsync(
                observerRow => observerRow.PublicKey == observer.PublicKey.ToArray(),
                token
            );
            row.OnlineSince = null;
            await db.SaveChangesAsync(token);
        }
        await RepeaterActivityDetector(database, new LifecycleClock { Now = gap })
            .CheckAsync(gap, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(0, finding.ReportingObservers);
        Assert.Equal(1, finding.UsualObservers);
    }

    [PgmqFact]
    public async Task Repeater_activity_marks_a_quiet_node_unknown_from_the_outset()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, false, token);

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(0, finding.ReportingObservers);
            Assert.Equal(1, finding.UsualObservers);
            Assert.Equal(now, finding.DetectedAt);
        }

        // The listener reports again and the same occurrence becomes a warning.
        var later = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = later })
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.False(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(now, finding.DetectedAt);
        }
    }

    [PgmqFact]
    public async Task Repeater_activity_advert_recovers_an_open_warning()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        var fresh = now + Duration.FromHours(1);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, fresh.ToDateTimeOffset()),
            fresh.ToDateTimeOffset(),
            token
        );
        await SetRepeaterObserverReportingAsync(database, observer, fresh, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = fresh })
            .CheckAsync(fresh, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.Null(finding.Open);
        Assert.Equal(fresh, finding.RecoveredAt);
        Assert.Equal(fresh, finding.LastAdvert);
        Assert.Equal(fresh, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Repeater_activity_ignores_observer_and_moderated_identities()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var moderated = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        // Both advertised repeaters are heard by the reporting observer, so only the
        // identity filters keep them out of the detector.
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(observer, at), at, token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(moderated, at),
            at.AddMinutes(1),
            token
        );
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await using (var db = database.CreateDbContext())
        {
            db.IdentityPolicies.Add(
                new IdentityPolicy { PublicKey = moderated.PublicKey.ToArray(), Excluded = true }
            );
            await db.SaveChangesAsync(token);
        }

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RepeaterActivityFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Repeater_activity_does_not_use_suppressed_hearings()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var heard = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        await using (var db = database.CreateDbContext())
        {
            // Suppression removes the hearing from statistical participation, so the
            // node has no known listener left and the silence cannot be called.
            await db
                .MeshPacketReceptions.Where(row => row.Id == heard)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.Suppressed, true),
                    token
                );
        }
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RepeaterActivityFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Repeater_activity_short_retention_turns_warnings_unknown_and_still_recovers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // Ten minutes of detail cannot re-establish that forwarding was absent for 50
        // hours, so the existing warning becomes unknown instead of staying confirmed.
        var shortRetention = new HistoryRetention("00:10:00");
        var later = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = later }, shortRetention)
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.True(finding.CoverageUnknown);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(later, finding.CheckedAt);
        }

        // Positive activity is still directly visible and ends the occurrence.
        var recoveredAt = later + Duration.FromHours(1);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, recoveredAt.ToDateTimeOffset()),
            recoveredAt.ToDateTimeOffset(),
            token
        );
        await SetRepeaterObserverReportingAsync(database, observer, recoveredAt, true, token);
        await RepeaterActivityDetector(
                database,
                new LifecycleClock { Now = recoveredAt },
                shortRetention
            )
            .CheckAsync(recoveredAt, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.Null(finding.Open);
            Assert.False(finding.CoverageUnknown);
            Assert.Equal(recoveredAt, finding.RecoveredAt);
            Assert.Equal(recoveredAt, finding.LastAdvert);
        }
    }

    [PgmqFact]
    public async Task Repeater_activity_delayed_advert_signed_before_detection_recovers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // The advert was signed 48 hours before the detection but only processed after
        // the check, so it lifts the node out of the quiet interval now.
        var signedBeforeDetection = at.AddHours(3);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, signedBeforeDetection),
            signedBeforeDetection,
            token
        );
        var later = Instant.FromDateTimeOffset(at.AddHours(52));
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = later })
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(Instant.FromDateTimeOffset(signedBeforeDetection), finding.LastAdvert);
    }

    [PgmqFact]
    public async Task Repeater_activity_newly_processed_reception_arrived_before_detection_recovers()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // The reception arrived before the detection but was only processed afterwards.
        var arrivedBeforeDetection = at.AddHours(4);
        await ReceiveAndProcessAsync(
            database,
            observer,
            ForwardedFlood(repeater),
            arrivedBeforeDetection,
            token
        );
        var later = Instant.FromDateTimeOffset(at.AddHours(52));
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = later })
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.Null(finding.Open);
        Assert.Equal(later, finding.RecoveredAt);
        Assert.Equal(Instant.FromDateTimeOffset(arrivedBeforeDetection), finding.LastForwarding);
    }

    [PgmqFact]
    public async Task Repeater_activity_policy_change_alone_does_not_recover()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(51));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        // The longer limit makes the node look active, but no new evidence arrived.
        var later = now + Duration.FromHours(1);
        await SetRepeaterObserverReportingAsync(database, observer, later, true, token);
        await RepeaterActivityDetector(
                database,
                new LifecycleClock { Now = later },
                lifecycle: RepeaterLifecycle(Duration.FromHours(100))
            )
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.False(finding.CoverageUnknown);
        Assert.Equal((long)Duration.FromHours(50).TotalSeconds, finding.LimitSeconds);
        Assert.Equal(later, finding.CheckedAt);
        var gap = later + Duration.FromHours(1);
        await RepeaterActivityDetector(
                database,
                new LifecycleClock { Now = gap },
                lifecycle: RepeaterLifecycle(Duration.FromHours(100))
            )
            .CheckAsync(gap, token);
        await db.Entry(finding).ReloadAsync(token);
        Assert.True(finding.Open);
        Assert.True(finding.CoverageUnknown);
        Assert.Equal(0, finding.ReportingObservers);
        Assert.Null(finding.RecoveredAt);
    }

    [PgmqFact]
    public async Task Repeater_activity_recomputes_forwarding_after_prefix_policy_and_suppression()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvert(repeater, at),
            at.AddMinutes(1),
            token
        );
        var forwarded = await ReceiveAndProcessAsync(
            database,
            observer,
            ForwardedFlood(repeater),
            at.AddHours(40),
            token
        );
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(100));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.Equal(Instant.FromDateTimeOffset(at.AddHours(40)), finding.LastForwarding);
        }

        // A wider prefix requirement makes the old evidence ineligible, and the stored
        // value must follow the current evidence rather than survive it.
        var wider = now + Duration.FromHours(1);
        await RepeaterActivityDetector(
                database,
                new LifecycleClock { Now = wider },
                policy: new HopPrefixPolicy(3)
            )
            .CheckAsync(wider, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Null(finding.LastForwarding);
        }

        // The evidence returns, but it is still older than the limit, so it refreshes
        // the stored value without closing the occurrence.
        var restored = wider + Duration.FromHours(1);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = restored })
            .CheckAsync(restored, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(Instant.FromDateTimeOffset(at.AddHours(40)), finding.LastForwarding);
        }

        // Suppression removes the evidence again; missing evidence never recovers.
        await using (var db = database.CreateDbContext())
        {
            await db
                .MeshPacketReceptions.Where(row => row.Id == forwarded)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.Suppressed, true),
                    token
                );
        }
        var suppressed = restored + Duration.FromHours(1);
        await RepeaterActivityDetector(database, new LifecycleClock { Now = suppressed })
            .CheckAsync(suppressed, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.RepeaterActivityFindings.SingleAsync(
                row => row.NodeId == nodeId,
                token
            );
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Null(finding.LastForwarding);
        }
    }

    [PgmqFact]
    public async Task Repeater_activity_warns_at_the_exact_lifecycle_boundary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(repeater, at), at, token);
        await ReceiveAndProcessAsync(database, observer, ForwardedFlood(repeater), at, token);
        var nodeId = await ReadNodeIdAsync(database, repeater, token);
        var now = Instant.FromDateTimeOffset(at.AddHours(50));
        await SetRepeaterObserverReportingAsync(database, observer, now, true, token);

        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = await db.RepeaterActivityFindings.SingleAsync(
            row => row.NodeId == nodeId,
            token
        );
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal((long)Duration.FromHours(50).TotalSeconds, finding.LimitSeconds);
        Assert.Equal(Instant.FromDateTimeOffset(at), finding.LastAdvert);
        Assert.Equal(Instant.FromDateTimeOffset(at), finding.LastForwarding);
    }

    [PgmqFact]
    public async Task Repeater_activity_batches_candidates_in_keyset_pages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUnixTimeSeconds(1_800_000_000);
        var stale = (now - Duration.FromHours(51)).ToUnixTimeSeconds();
        await using (var db = database.CreateDbContext())
        {
            for (var index = 0; index < 257; index++)
            {
                db.MeshNodes.Add(
                    new MeshNode
                    {
                        Id = Guid.CreateVersion7(),
                        PublicKey =
                        [
                            .. Guid.NewGuid().ToByteArray(),
                            .. Guid.NewGuid().ToByteArray(),
                        ],
                        SourceType = MeshNodeSourceType.ObservedAdvert,
                        Role = NodeRole.Repeater,
                        AdvertMetadataTimestamp = stale,
                    }
                );
            }
            await db.SaveChangesAsync(token);
        }
        var before = database.KnowledgeReads.Count;

        // Two hundred and fifty-six nodes fill the first page; the remaining node needs
        // a second keyset query. Nobody heard any of them, so no occurrence is claimed.
        await RepeaterActivityDetector(database, new LifecycleClock { Now = now })
            .CheckAsync(now, token);

        var pages = database
            .KnowledgeReads.Commands.Skip(before)
            .Count(command =>
                command.Contains("FROM node_information", StringComparison.Ordinal)
                && command.Contains("AdvertMetadataTimestamp", StringComparison.Ordinal)
                && command.Contains("LIMIT", StringComparison.Ordinal)
            );
        Assert.Equal(2, pages);
        await using var assert = database.CreateDbContext();
        Assert.Empty(await assert.RepeaterActivityFindings.ToArrayAsync(token));
    }

    // Builds the detector exactly as the Worker composes it, with the default
    // lifecycle and retention used by the tests.
    private static RepeaterActivityManager RepeaterActivityDetector(
        TestDatabase database,
        IClock clock,
        HistoryRetention? retention = null,
        HopPrefixPolicy? policy = null,
        NodeLifecyclePolicy? lifecycle = null
    ) =>
        new(
            database,
            clock,
            lifecycle ?? NodeLifecycleConfiguration.Read(_ => null),
            policy ?? database.Policy,
            retention ?? new HistoryRetention()
        );

    private static NodeLifecyclePolicy RepeaterLifecycle(Duration staleAfter)
    {
        var policy = NodeLifecycleConfiguration.Read(_ => null);
        return policy with { Repeater = policy.Repeater with { StaleAfter = staleAfter } };
    }

    // A repeater flood whose two-byte first hop names the repeater, which the existing
    // path assessment resolves to a strong attribution.
    private static byte[] ForwardedFlood(AdvertSigningKey repeater) =>
        PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.RawCustom,
                [1],
                repeater.PublicKey.AsSpan(..2),
                2
            )
        );

    // Registers the observer's status cadence. The detector judges reporting from the
    // server arrival, never from the device timestamp.
    private static async Task SetRepeaterObserverReportingAsync(
        TestDatabase database,
        AdvertSigningKey observer,
        Instant at,
        bool reporting,
        CancellationToken cancellationToken
    )
    {
        await using var db = database.CreateDbContext();
        var row = await db.Observers.SingleAsync(
            observerRow => observerRow.PublicKey == observer.PublicKey.ToArray(),
            cancellationToken
        );
        row.StatusIntervalSeconds = 60;
        row.LastStatusArrival = reporting ? at : at - Duration.FromHours(2);
        row.LastStatusAt = reporting ? at : at - Duration.FromHours(2);
        // A silent station is not explicitly offline: it simply stopped reporting.
        row.OnlineSince = at - Duration.FromHours(1);
        await db.SaveChangesAsync(cancellationToken);
    }
}
