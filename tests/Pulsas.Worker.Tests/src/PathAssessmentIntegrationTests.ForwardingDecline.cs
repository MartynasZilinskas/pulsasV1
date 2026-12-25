using System.Buffers.Text;
using System.Security.Cryptography;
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
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using Pulsas.Persistence.Regions;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Forwarding_decline_warns_while_the_repeater_keeps_advertising()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        // A repeated check refreshes the same occurrence instead of opening another.
        var later = now + Duration.FromMinutes(10);
        await TouchObserverAsync(database, scene, later, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var db = database.CreateDbContext();
        var finding = Assert.Single(
            await db
                .ForwardingDeclineFindings.Where(row => row.NodeId == scene.RepeaterId)
                .ToArrayAsync(token)
        );
        Assert.True(finding.Open);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(now, finding.DetectedAt);
        Assert.Equal(later, finding.CheckedAt);
        Assert.Equal(scene.From, finding.From);
        Assert.Equal(scene.To, finding.To);
        // The fresh advert is what separates this from an inactive repeater.
        Assert.Equal(now - Duration.FromHours(1), finding.LastAdvert);
        Assert.Equal(0, finding.Forwarded);
        Assert.Equal(2 * scene.BaselineForwarded, finding.ExpectedForwarded);
        Assert.Equal(2 * scene.RegionalCurrent, finding.RegionalTraffic);
        Assert.Equal(2 * scene.RegionalBaseline, finding.ExpectedRegionalTraffic);
        Assert.Equal(1, finding.ReportingObservers);
        Assert.Equal(1, finding.UsualObservers);
        Assert.Equal(3, finding.BaselineDays);
        Assert.Equal(database.Policy.MinimumBytes, finding.MinimumHopPrefixBytes);
        Assert.False(finding.InsufficientEvidence);
        Assert.Equal(
            now - Duration.FromHours(1),
            Instant.FromUnixTimeSeconds(
                await db
                    .MeshNodes.Where(node => node.Id == scene.RepeaterId)
                    .Select(node => node.AdvertMetadataTimestamp!.Value)
                    .SingleAsync(token)
            )
        );
    }

    [PgmqFact]
    public async Task Forwarding_decline_ordinary_quiet_period_does_not_warn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            currentFirst: 10,
            currentSecond: 10,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ForwardingDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Forwarding_decline_requires_the_drop_in_both_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            currentFirst: 0,
            currentSecond: 10,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ForwardingDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Forwarding_decline_late_arrival_keeps_the_occurrence_unknown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        // A late reception invalidates the completed hour. The confirmed state stays
        // open but becomes uncertain instead of being reread as zero traffic.
        var late = await AddForwardingReceptionAsync(
            database,
            scene,
            scene.From + Duration.FromMinutes(30),
            compacted: false,
            token
        );
        var later = now + Duration.FromMinutes(10);
        await TouchObserverAsync(database, scene, later, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.ForwardingDeclineFindings.SingleAsync(
                row => row.NodeId == scene.RepeaterId,
                token
            );
            Assert.True(finding.Open);
            Assert.True(finding.InsufficientEvidence);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(later, finding.CheckedAt);
        }

        // Once the hour is compacted again the same occurrence is confirmed again.
        await using (var db = database.CreateDbContext())
        {
            await db
                .MeshPacketReceptions.Where(row => row.Id == late)
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.TrafficCompacted, true),
                    token
                );
        }
        await TouchObserverAsync(database, scene, later, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);
        await using var assert = database.CreateDbContext();
        var recovered = await assert.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(recovered.Open);
        Assert.False(recovered.InsufficientEvidence);
        Assert.Equal(0, recovered.Forwarded);
    }

    [PgmqFact]
    public async Task Forwarding_decline_recovers_only_after_two_healthy_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        // Three payloads in each hour is above the drop threshold but still below
        // half of the usual volume, so it is not yet positive recovery evidence.
        await SetForwardingAsync(database, scene, 3, token);
        var partial = now + Duration.FromMinutes(10);
        await TouchObserverAsync(database, scene, partial, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(partial))
            .CheckAsync(partial, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.ForwardingDeclineFindings.SingleAsync(
                row => row.NodeId == scene.RepeaterId,
                token
            );
            Assert.True(finding.Open);
            Assert.Null(finding.RecoveredAt);
            Assert.Equal(6, finding.Forwarded);
        }

        await SetForwardingAsync(database, scene, 5, token);
        var recoveredAt = now + Duration.FromMinutes(20);
        await TouchObserverAsync(database, scene, recoveredAt, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(recoveredAt))
            .CheckAsync(recoveredAt, token);
        await using (var db = database.CreateDbContext())
        {
            var finding = await db.ForwardingDeclineFindings.SingleAsync(
                row => row.NodeId == scene.RepeaterId,
                token
            );
            Assert.Null(finding.Open);
            Assert.Equal(recoveredAt, finding.RecoveredAt);
            Assert.False(finding.InsufficientEvidence);
            Assert.Equal(10, finding.Forwarded);
        }
    }

    [PgmqFact]
    public async Task Forwarding_decline_quiet_region_is_insufficient_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            regionalCurrent: 5,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = await db.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.InsufficientEvidence);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(1, finding.ReportingObservers);
        Assert.Equal(10, finding.RegionalTraffic);
    }

    [PgmqFact]
    public async Task Forwarding_decline_missing_usual_observer_is_insufficient_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            reporting: false,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        var finding = await db.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.InsufficientEvidence);
        Assert.Null(finding.RecoveredAt);
        Assert.Equal(0, finding.ReportingObservers);
        Assert.Equal(1, finding.UsualObservers);
    }

    [PgmqFact]
    public async Task Forwarding_decline_ignores_a_stale_repeater()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var stale = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        await SeedForwardingDeclineSceneAsync(
            database,
            now,
            stale,
            observer,
            advertAgeHours: 51,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ForwardingDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Forwarding_decline_requires_three_observed_baseline_days()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        // All three network hours are complete, but only one day has a relay row for
        // this repeater. A single busy day cannot become its usual volume.
        await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            baselineFirst: 100,
            baselineSecond: 100,
            observedBaselineDays: 1,
            token: token
        );

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var db = database.CreateDbContext();
        Assert.Empty(await db.ForwardingDeclineFindings.ToArrayAsync(token));
    }

    [PgmqFact]
    public async Task Forwarding_decline_requires_listener_traffic_in_both_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var bystander = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        await using (var db = database.CreateDbContext())
        {
            // The usual listener hears the first hour but not the second. A busy
            // bystander keeps the region active; one covered hour is not enough.
            var bystanderId = Guid.CreateVersion7();
            db.Observers.Add(
                new StoredObserver
                {
                    Id = bystanderId,
                    PublicKey = bystander.PublicKey.ToArray(),
                    StatusIntervalSeconds = 60,
                    LastStatusArrival = now - Duration.FromSeconds(30),
                    LastStatusAt = now - Duration.FromSeconds(30),
                    OnlineSince = now - Duration.FromHours(1),
                }
            );
            await db.SaveChangesAsync(token);
            var second = scene.From + Duration.FromHours(1);
            await db
                .MeshPacketReceptions.Where(row =>
                    row.ArrivedAt >= second
                    && row.ArrivedAt < second + Duration.FromHours(1)
                    && row.RegionCode == scene.Region
                    && row.ObserverId == scene.ObserverId
                )
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.ObserverId, bystanderId),
                    token
                );
        }

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.InsufficientEvidence);
        Assert.Equal(1, finding.ReportingObservers);
        Assert.Equal(1, finding.UsualObservers);
    }

    [PgmqFact]
    public async Task Forwarding_decline_requires_each_usual_listener_in_both_hours()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var secondObserver = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        var secondObserverId = Guid.CreateVersion7();
        await using (var db = database.CreateDbContext())
        {
            db.Observers.Add(
                new StoredObserver
                {
                    Id = secondObserverId,
                    PublicKey = secondObserver.PublicKey.ToArray(),
                    StatusIntervalSeconds = 60,
                    LastStatusArrival = now - Duration.FromSeconds(30),
                    LastStatusAt = now - Duration.FromSeconds(30),
                    OnlineSince = now - Duration.FromHours(1),
                }
            );
            // The second listener is also usual: it heard the repeater advertise
            // during the baseline.
            var baselineAt = scene.From - Duration.FromDays(1);
            var (packetId, receptionId) = AddForwardingReception(
                db,
                secondObserverId,
                scene.BrokerId,
                scene.Region,
                baselineAt,
                PacketType.Advert,
                compacted: true
            );
            db.NeighbourObservations.Add(
                new StoredNeighbourObservation
                {
                    Id = Guid.CreateVersion7(),
                    SourcePacketId = packetId,
                    SourceReceptionId = receptionId,
                    ObserverId = secondObserverId,
                    AdvertiserNodeId = scene.RepeaterId,
                    FirstHeardAt = baselineAt,
                    LastHeardAt = baselineAt,
                }
            );
            await db.SaveChangesAsync(token);
            // Each listener now covers only one current hour. The region is still
            // fully busy, but no single listener has the complete pair.
            var second = scene.From + Duration.FromHours(1);
            await db
                .MeshPacketReceptions.Where(row =>
                    row.ArrivedAt >= second
                    && row.ArrivedAt < second + Duration.FromHours(1)
                    && row.RegionCode == scene.Region
                    && row.ObserverId == scene.ObserverId
                )
                .ExecuteUpdateAsync(
                    update => update.SetProperty(row => row.ObserverId, secondObserverId),
                    token
                );
        }

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.InsufficientEvidence);
        Assert.Equal(2, finding.ReportingObservers);
        Assert.Equal(2, finding.UsualObservers);
    }

    [PgmqFact]
    public async Task Forwarding_decline_compares_the_region_on_the_same_baseline_days()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            baselineDays: 7,
            observedBaselineDays: 3,
            token: token
        );
        // Four complete days carry plenty of regional traffic but no relay row for
        // this repeater. Only its three observed days may set its usual region.
        await using (var db = database.CreateDbContext())
        {
            for (var offset = 4; offset <= 7; offset++)
            {
                for (var hour = 0; hour < 2; hour++)
                {
                    var start = scene.From - Duration.FromDays(offset) + Duration.FromHours(hour);
                    for (var index = 0; index < 80; index++)
                    {
                        AddForwardingReception(
                            db,
                            scene.ObserverId,
                            scene.BrokerId,
                            scene.Region,
                            start + Duration.FromMinutes(1 + index % 50),
                            PacketType.RawCustom,
                            compacted: true
                        );
                    }
                }
            }
            await db.SaveChangesAsync(token);
        }

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.Equal(3, finding.BaselineDays);
        // The three observed days average twenty payloads per hour, so the current
        // twenty is busy. Counting the busier unobserved days would hide the decline.
        Assert.False(finding.InsufficientEvidence);
        Assert.Equal(2 * scene.RegionalBaseline, finding.ExpectedRegionalTraffic);
        Assert.Equal(2 * scene.RegionalCurrent, finding.RegionalTraffic);
    }

    [PgmqFact]
    public async Task Forwarding_decline_ignores_observer_and_moderated_identities()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        using var secondObserver = AdvertSigningKey.Generate();
        using var moderated = GenerateExcludingPrefix(observer.PublicKey[0]);
        using var observerIdentity = GenerateExcludingPrefix(moderated.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        var moderatedScene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            moderated,
            secondObserver,
            token: token
        );
        // The same identity is also an observer, so it cannot be a repeater subject.
        var observerScene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            observerIdentity,
            observerIdentity,
            token: token
        );
        await using (var db = database.CreateDbContext())
        {
            db.IdentityPolicies.Add(
                new IdentityPolicy { PublicKey = moderated.PublicKey.ToArray(), Excluded = true }
            );
            await db.SaveChangesAsync(token);
        }

        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);

        await using var assert = database.CreateDbContext();
        var finding = Assert.Single(await assert.ForwardingDeclineFindings.ToArrayAsync(token));
        Assert.Equal(scene.RepeaterId, finding.NodeId);
        Assert.NotEqual(moderatedScene.RepeaterId, finding.NodeId);
        Assert.NotEqual(observerScene.RepeaterId, finding.NodeId);
    }

    [PgmqFact]
    public async Task Forwarding_decline_incomplete_or_pruned_hours_do_not_warn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        using var observer = AdvertSigningKey.Generate();
        using var repeater = GenerateExcludingPrefix(observer.PublicKey[0]);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var scene = await SeedForwardingDeclineSceneAsync(
            database,
            now,
            repeater,
            observer,
            token: token
        );
        var prunedBaseline = scene.From - Duration.FromDays(1);
        await PruneHoursAsync(database, [prunedBaseline], token);

        // Only two baseline days remain, so no occurrence is opened.
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        await using (var db = database.CreateDbContext())
        {
            Assert.Empty(await db.ForwardingDeclineFindings.ToArrayAsync(token));
        }

        await UnpruneHoursAsync(database, [prunedBaseline], token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
            .CheckAsync(now, token);
        var later = now + Duration.FromMinutes(10);
        await PruneHoursAsync(database, [scene.From], token);
        await TouchObserverAsync(database, scene, later, true, token);
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(later))
            .CheckAsync(later, token);

        await using var assert = database.CreateDbContext();
        var finding = await assert.ForwardingDeclineFindings.SingleAsync(
            row => row.NodeId == scene.RepeaterId,
            token
        );
        Assert.True(finding.Open);
        Assert.True(finding.InsufficientEvidence);
        Assert.Equal(later, finding.CheckedAt);
    }

    [PgmqFact]
    public async Task Forwarding_decline_batches_candidates_in_keyset_pages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        var now = Instant.FromUtc(2026, 12, 1, 12, 0);
        var advert = (now - Duration.FromHours(1)).ToUnixTimeSeconds();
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
                        AdvertMetadataTimestamp = advert,
                    }
                );
            }
            await db.SaveChangesAsync(token);
        }
        var before = database.KnowledgeReads.Count;

        // The current hours have no completed rows, so no occurrence is claimed. The
        // catalogue still needs two keyset pages.
        await ForwardingDeclineDetector(database, new FixedAssessmentClock(now))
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
        Assert.Empty(await assert.ForwardingDeclineFindings.ToArrayAsync(token));
    }

    private static ForwardingDeclineManager ForwardingDeclineDetector(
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

    private record ForwardingDeclineScene(
        Guid RepeaterId,
        Guid ObserverId,
        Guid BrokerId,
        string Region,
        Instant From,
        Instant To,
        int BaselineForwarded,
        int RegionalBaseline,
        int RegionalCurrent
    );

    private static async Task<ForwardingDeclineScene> SeedForwardingDeclineSceneAsync(
        TestDatabase database,
        Instant now,
        AdvertSigningKey repeater,
        AdvertSigningKey observer,
        int baselineFirst = 10,
        int baselineSecond = 10,
        int currentFirst = 0,
        int currentSecond = 0,
        int regionalBaseline = 20,
        int regionalCurrent = 20,
        int baselineDays = 3,
        int? observedBaselineDays = null,
        int advertAgeHours = 1,
        bool reporting = true,
        CancellationToken token = default
    )
    {
        var end = HistoryRetention.Hour(now);
        var from = end - Duration.FromHours(2);
        var prefix = database.Policy.MinimumBytes;
        var creditedDays = observedBaselineDays ?? baselineDays;
        const string regionCode = "TST";
        var brokerId = Guid.CreateVersion7();
        var observerId = Guid.CreateVersion7();
        var repeaterId = Guid.CreateVersion7();
        await using var db = database.CreateDbContext();
        if (!await db.Regions.AnyAsync(row => row.Code == regionCode, token))
        {
            db.Regions.Add(
                new StoredRegion
                {
                    Id = Guid.CreateVersion7(),
                    Code = regionCode,
                    CountryCode = "LT",
                }
            );
            await db.SaveChangesAsync(token);
        }
        db.Brokers.Add(
            new StoredBroker
            {
                Id = brokerId,
                Name = "forwarding-decline",
                Endpoint = $"ws://forwarding-{Guid.NewGuid():N}.invalid/mqtt",
                ModifiedAt = now,
            }
        );
        db.Observers.Add(
            new StoredObserver
            {
                Id = observerId,
                PublicKey = observer.PublicKey.ToArray(),
                StatusIntervalSeconds = 60,
                LastStatusArrival = reporting
                    ? now - Duration.FromSeconds(30)
                    : now - Duration.FromHours(2),
                LastStatusAt = reporting
                    ? now - Duration.FromSeconds(30)
                    : now - Duration.FromHours(2),
                OnlineSince = now - Duration.FromHours(1),
            }
        );
        db.MeshNodes.Add(
            new MeshNode
            {
                Id = repeaterId,
                PublicKey = repeater.PublicKey.ToArray(),
                SourceType = MeshNodeSourceType.ObservedAdvert,
                Role = NodeRole.Repeater,
                AdvertMetadataTimestamp = (
                    now - Duration.FromHours(advertAgeHours)
                ).ToUnixTimeSeconds(),
            }
        );
        var hours =
            new List<(Instant Start, int Forwarded, int Regional, bool Observed, bool Credited)>();
        for (var offset = 1; offset <= baselineDays; offset++)
        {
            var first = from - Duration.FromDays(offset);
            var credited = offset <= creditedDays;
            hours.Add((first, baselineFirst, regionalBaseline, true, credited));
            hours.Add(
                (first + Duration.FromHours(1), baselineSecond, regionalBaseline, true, credited)
            );
        }
        hours.Add((from, currentFirst, regionalCurrent, false, true));
        hours.Add((from + Duration.FromHours(1), currentSecond, regionalCurrent, false, true));
        foreach (var (start, forwarded, regional, observed, credited) in hours)
        {
            AddForwardingHour(
                db,
                repeaterId,
                observerId,
                brokerId,
                regionCode,
                prefix,
                start,
                forwarded,
                regional,
                observed,
                credited,
                addTrafficHour: !await db.TrafficHours.AnyAsync(row => row.Start == start, token)
            );
        }
        await db.SaveChangesAsync(token);
        return new(
            repeaterId,
            observerId,
            brokerId,
            regionCode,
            from,
            end,
            baselineFirst,
            regionalBaseline,
            regionalCurrent
        );
    }

    private static void AddForwardingHour(
        TrackingDbContext db,
        Guid repeaterId,
        Guid observerId,
        Guid brokerId,
        string region,
        int prefix,
        Instant start,
        int forwarded,
        int regional,
        bool observed,
        bool credited,
        bool addTrafficHour
    )
    {
        var completed = start + Duration.FromHours(1);
        if (addTrafficHour)
        {
            db.TrafficHours.Add(
                new TrafficHour
                {
                    Start = start,
                    CompletedAt = completed,
                    LinksCompletedAt = completed,
                    MinimumHopPrefixBytes = prefix,
                    Totals = "{}",
                }
            );
        }
        if (credited)
        {
            db.RelayTrafficHours.Add(
                new RelayTrafficHour
                {
                    Start = start,
                    NodeId = repeaterId,
                    NonAdvertPayloads = forwarded,
                    NetworkNonAdvertPayloads = regional,
                }
            );
        }
        for (var index = 0; index < regional; index++)
        {
            AddForwardingReception(
                db,
                observerId,
                brokerId,
                region,
                start + Duration.FromMinutes(1 + index % 50),
                PacketType.RawCustom,
                compacted: true
            );
        }
        if (!observed)
        {
            return;
        }
        var (packetId, receptionId) = AddForwardingReception(
            db,
            observerId,
            brokerId,
            region,
            start,
            PacketType.Advert,
            compacted: true
        );
        db.NeighbourObservations.Add(
            new StoredNeighbourObservation
            {
                Id = Guid.CreateVersion7(),
                SourcePacketId = packetId,
                SourceReceptionId = receptionId,
                ObserverId = observerId,
                AdvertiserNodeId = repeaterId,
                FirstHeardAt = start,
                LastHeardAt = start,
            }
        );
    }

    private static (Guid PacketId, Guid ReceptionId) AddForwardingReception(
        TrackingDbContext db,
        Guid observerId,
        Guid brokerId,
        string region,
        Instant at,
        PacketType type,
        bool compacted
    )
    {
        var raw = Guid.NewGuid().ToByteArray();
        var hash = SHA256.HashData(raw);
        var contentId = Guid.CreateVersion7();
        var packetId = Guid.CreateVersion7();
        var receptionId = Guid.CreateVersion7();
        db.PacketContents.Add(
            new StoredPacketContent
            {
                Id = contentId,
                Type = type,
                Payload = raw,
                PayloadHash = hash,
            }
        );
        db.MeshPackets.Add(
            new MeshPacket
            {
                Id = packetId,
                ContentId = contentId,
                Type = type,
                RouteType = RouteType.Flood,
                PacketHash = hash,
                ShortHash = Base64Url.EncodeToString(hash),
                PayloadHash = hash,
                RawPacket = raw,
                PathPrefixWidth = 1,
            }
        );
        db.MeshPacketReceptions.Add(
            new MeshPacketReception
            {
                Id = receptionId,
                BrokerId = brokerId,
                ObserverId = observerId,
                RegionCode = region,
                PacketId = packetId,
                ArrivedAt = at,
                AdvertRejectionProcessed = true,
                TrafficCompacted = compacted,
                Signal = new() { Rssi = -70, Snr = 8.5 },
            }
        );
        return (packetId, receptionId);
    }

    private static async Task<Guid> AddForwardingReceptionAsync(
        TestDatabase database,
        ForwardingDeclineScene scene,
        Instant at,
        bool compacted,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var (_, receptionId) = AddForwardingReception(
            db,
            scene.ObserverId,
            scene.BrokerId,
            scene.Region,
            at,
            PacketType.RawCustom,
            compacted
        );
        await db.SaveChangesAsync(token);
        return receptionId;
    }

    private static async Task SetForwardingAsync(
        TestDatabase database,
        ForwardingDeclineScene scene,
        int value,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var starts = new[] { scene.From, scene.From + Duration.FromHours(1) };
        await db
            .RelayTrafficHours.Where(row =>
                row.NodeId == scene.RepeaterId && starts.Contains(row.Start)
            )
            .ExecuteUpdateAsync(
                update => update.SetProperty(row => row.NonAdvertPayloads, value),
                token
            );
    }

    private static async Task TouchObserverAsync(
        TestDatabase database,
        ForwardingDeclineScene scene,
        Instant at,
        bool reporting,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        var observer = await db.Observers.SingleAsync(row => row.Id == scene.ObserverId, token);
        observer.StatusIntervalSeconds = 60;
        observer.LastStatusArrival = reporting
            ? at - Duration.FromSeconds(30)
            : at - Duration.FromHours(2);
        observer.LastStatusAt = observer.LastStatusArrival;
        observer.OnlineSince = at - Duration.FromHours(1);
        await db.SaveChangesAsync(token);
    }

    private static async Task PruneHoursAsync(
        TestDatabase database,
        Instant[] starts,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        db.TrafficPruningHours.AddRange(
            starts.Select(start => new TrafficPruningHour { Start = start })
        );
        await db.SaveChangesAsync(token);
    }

    private static async Task UnpruneHoursAsync(
        TestDatabase database,
        Instant[] starts,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await db
            .TrafficPruningHours.Where(row => starts.Contains(row.Start))
            .ExecuteDeleteAsync(token);
    }
}
