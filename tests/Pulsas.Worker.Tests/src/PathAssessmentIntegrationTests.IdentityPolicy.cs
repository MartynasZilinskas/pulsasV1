using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private static async Task<string> AdminAsync(
        TestDatabase database,
        int expected,
        string[] arguments,
        CancellationToken cancellationToken
    )
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList =
            {
                Path.Combine(AppContext.BaseDirectory, "Pulsas.DatabaseSetup.dll"),
                "identity",
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["ConnectionStrings__pulsas"] = database.ConnectionString;
        start.Environment["Deletion__BackupHandling"] = "NoCopies";
        start.Environment["Paths__MinimumHopPrefixBytes"] = database.Policy.MinimumBytes.ToString();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        Assert.True(process.ExitCode == expected, await errors);
        return await output;
    }

    [PgmqFact]
    public async Task Identity_policy_blocks_queued_adverts_before_discovery_and_suppresses_pending_content()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        var raw = SignedAdvert(relay, at);
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at, token);
        await AdminAsync(database, 0, ["block", key, "--confirm", key], token);
        await using var db = database.CreateDbContext();
        async Task<bool> Next(string queue)
        {
            await using var delivery = database.CreateDbContext();
            return await CreateProcessor(database, delivery).ProcessNextAsync(queue, token);
        }
        Assert.True(await Next(database.Options.IngestionQueue));
        Assert.False(await Next(database.Options.ContentQueue));
        Assert.False(await db.MeshNodes.AnyAsync(token));
        Assert.False(await db.MeshPacketReceptions.AnyAsync(token));
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at, token);
        Assert.False(await Next(database.Options.IngestionQueue));
        await AdminAsync(database, 0, ["unblock", key, "--confirm", key], token);
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at, token);
        Assert.True(await Next(database.Options.IngestionQueue));
        await AdminAsync(database, 0, ["block", key, "--confirm", key], token);
        Assert.True(await Next(database.Options.ContentQueue));
        Assert.True((await db.MeshPacketReceptions.SingleAsync(token)).Suppressed);
        Assert.False(await db.EligibleReceptions.AnyAsync(token));
        Assert.False(await db.ReceptionPathAssessments.AnyAsync(token));
        Assert.False(
            await db.MeshNodes.AnyAsync(n => n.PublicKey == relay.PublicKey.ToArray(), token)
        );
        var traffic = new TrafficCompactionManager(database, new(), database.Policy);
        Assert.Equal(
            ITrafficCompactionManager.Outcome.Completed,
            await traffic.CompactAsync(
                new(
                    HistoryRetention.Hour(Instant.FromDateTimeOffset(at)),
                    SystemClock.Instance.GetCurrentInstant()
                ),
                token
            )
        );
        await AdminAsync(database, 0, ["unblock", key, "--confirm", key], token);
        await ReceiveAndProcessAsync(database, observer, raw, at.AddMinutes(2), token);
        Assert.True(
            await db.MeshNodes.AnyAsync(n => n.PublicKey == relay.PublicKey.ToArray(), token)
        );
        Assert.Equal(1, await db.EligibleReceptions.CountAsync(token));
    }

    [PgmqFact]
    public async Task Identity_policy_observer_exclusion_block_reversal_and_sample_correction_survive_replay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        var at = DateTimeOffset.FromUnixTimeSeconds(
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 7200
        );
        var receiver = new ReportReceiver(database, Options.Create(database.Options));
        async Task Status(int offset, bool accepted)
        {
            var report = JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    origin_id = key,
                    status = "online",
                    timestamp = at.AddSeconds(offset),
                    stats = new { uptime_secs = 900 + offset },
                }
            );
            await receiver.ReceiveReportAsync(
                new(
                    Guid.NewGuid(),
                    [.. report],
                    $"meshcore/TST/{key}/status",
                    "ws://synthetic.invalid/mqtt",
                    at.AddSeconds(offset)
                ),
                token
            );
            await using var delivery = database.CreateDbContext();
            Assert.Equal(
                accepted,
                await CreateProcessor(database, delivery)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        await Status(0, true);
        await Status(10, true);
        var raw = SignedAdvert(relay, at);
        await ReceiveAndProcessAsync(database, observer, raw, at, token);
        var kept = await ReceiveAndProcessAsync(database, other, raw, at, token);
        await using var db = database.CreateDbContext();
        var sample = await db
            .DeviceMeasurements.AsNoTracking()
            .SingleAsync(m => m.Metric == DeviceMetric.Uptime && m.Value == 910, token);
        var telemetry = new NodeTelemetryManager(database);
        var from = Instant.FromDateTimeOffset(at.AddMinutes(-1));
        Task<ImmutableArray<INodeTelemetryManager.Series>> Read() =>
            telemetry.ReadAsync(
                new(sample.NodeId, [new(from, from + Duration.FromHours(1))]),
                token
            );
        Assert.Equal(910, Assert.Single(await Read()).Latest.Value);
        await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token);
        Assert.Empty(await Read());
        Assert.Equal(kept, await db.EligibleReceptions.Select(r => r.Id).SingleAsync(token));
        await Status(20, true);
        await AdminAsync(database, 0, ["block", key, "--confirm", key], token);
        await Status(30, false);
        await ReceiveAsync(database, observer, raw, Guid.NewGuid(), at.AddMinutes(1), token);
        await Status(40, false);
        Assert.Equal(2, await db.MeshPacketReceptions.CountAsync(token));
        await AdminAsync(database, 0, ["unblock", key, "--confirm", key], token);
        Assert.Empty(await Read());
        await AdminAsync(database, 0, ["include", key, "--confirm", key], token);
        Assert.Equal(920, Assert.Single(await Read()).Latest.Value);
        var id = (
            await db
                .DeviceMeasurements.Where(m => m.Value == 920)
                .Select(m => m.Id)
                .SingleAsync(token)
        ).ToString();
        var otherKey = Convert.ToHexStringLower(other.PublicKey.AsSpan());
        await AdminAsync(database, 2, ["removeSample", otherKey, id, "--confirm", otherKey], token);
        await AdminAsync(database, 0, ["removeSample", key, id, "--confirm", key], token);
        await Status(20, true);
        Assert.Equal(910, Assert.Single(await Read()).Latest.Value);
        Assert.Equal(
            910,
            await db
                .Observers.Where(o => o.PublicKey == observer.PublicKey.ToArray())
                .Select(o => o.DeviceUptimeSeconds)
                .SingleAsync(token)
        );
        Assert.Equal(2, await db.EligibleReceptions.CountAsync(token));
    }

    [PgmqFact]
    public async Task Identity_policy_only_invalidates_the_selected_position_and_never_promotes_a_collision()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var from =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant()) - Duration.FromHours(2);
        var at = from.ToDateTimeOffset().AddMinutes(1);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        var raw = PacketCodec.Encode(
            PacketCodec.Create(
                RouteType.Flood,
                PacketType.RawCustom,
                [1],
                relay.PublicKey.AsSpan(..2),
                2
            )
        );
        var first = await ReceiveAndProcessAsync(database, observer, raw, at.AddSeconds(1), token);
        var second = await ReceiveAndProcessAsync(database, observer, raw, at.AddSeconds(2), token);
        await using var db = database.CreateDbContext();
        var other = NearKeyNode(relay.PublicKey, 2, "similar");
        db.MeshNodes.Add(other);
        await db.SaveChangesAsync(token);
        var id = await db
            .ResolvedHops.Where(h => h.ReceptionId == first)
            .Select(h => h.NodeId)
            .SingleAsync(token);
        var original = await db
            .ReceptionPathAssessments.Where(a => a.ReceptionId == second)
            .Select(a => a.Result)
            .SingleAsync(token);
        var to = from + Duration.FromHours(1);
        var graph = new PathEvidenceManager(database, database.Policy);
        var reader = new RepeaterTrafficManager(database, database.Policy);
        async Task<long> Count() =>
            (await reader.ReadAsync(new(id, from, to), token))
                .GetOrElse(() => throw new InvalidOperationException())
                .Network.ReceptionCount;
        Assert.Equal(2, await Count());
        await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token);
        Assert.Equal(0, await Count());
        var excluded = await graph.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(2, Assert.Single(excluded.Widths).Excluded);
        Assert.Empty(await graph.ReadNeighboursAsync(new(id, from, to), token));
        var third = await ReceiveAndProcessAsync(database, observer, raw, at.AddSeconds(3), token);
        var quality = await graph.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(1, Assert.Single(quality.Collisions).Ambiguous);
        Assert.False(await db.ResolvedHops.AnyAsync(h => h.ReceptionId == third, token));
        await AdminAsync(database, 0, ["include", key, "--confirm", key], token);
        var restored = await graph.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(2, Assert.Single(restored.Widths).Resolved);
        Assert.Single(await graph.ReadNeighboursAsync(new(id, from, to), token));
        var otherKey = Convert.ToHexStringLower(other.PublicKey);
        await AdminAsync(
            database,
            2,
            ["invalidateHop", otherKey, first.ToString(), "0", "--confirm", otherKey],
            token
        );
        await AdminAsync(
            database,
            0,
            ["invalidateHop", key, first.ToString(), "0", "--confirm", key],
            token
        );
        Assert.Equal(1, await Count());
        var revised = await graph.ReadQualityAsync(new(from, to, [], [], []), token);
        Assert.Equal(1, Assert.Single(revised.Widths).Resolved);
        await ResolvedHopProjection.BackfillAsync(db, true, token);
        Assert.Equal(second, await db.ResolvedHops.Select(h => h.ReceptionId).SingleAsync(token));
        Assert.Equal(
            original,
            await db
                .ReceptionPathAssessments.Where(a => a.ReceptionId == second)
                .Select(a => a.Result)
                .SingleAsync(token)
        );
    }

    [PgmqFact]
    public async Task Identity_policy_correcting_one_advert_preserves_independent_support_and_pruned_totals()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var relay = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var observer = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var start =
            HistoryRetention.Hour(SystemClock.Instance.GetCurrentInstant()) - Duration.FromHours(4);
        var at = start.ToDateTimeOffset();
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        var raw = SignedAdvertWithFirstHop(advertiser, at.AddMinutes(1), [relay.PublicKey[0]]);
        var first = await ReceiveAndProcessAsync(database, observer, raw, at.AddMinutes(1), token);
        await ReceiveAndProcessAsync(database, observer, raw, at.AddMinutes(31), token);
        await AdminAsync(
            database,
            0,
            ["invalidateHop", key, first.ToString(), "0", "--confirm", key],
            token
        );
        async Task AssertSupport(int minute, int expected)
        {
            var later = at.AddMinutes(minute);
            var id = await ReceiveAndProcessAsync(
                database,
                other,
                SignedAdvertWithFirstHop(advertiser, later, [relay.PublicKey[0]]),
                later,
                token
            );
            using var result = await ReadAssessmentAsync(database, id, token);
            var supports = result
                .RootElement.GetProperty("Hops")[0]
                .GetProperty("Candidates")[0]
                .GetProperty("Supports");
            var support = Assert.Single(supports.EnumerateArray());
            Assert.Equal(expected, support.GetProperty("Count").GetInt32());
            Assert.Equal("Incoming", support.GetProperty("Side").GetString());
            Assert.Equal("AdvertToUniqueFirstForwarder", support.GetProperty("Basis").GetString());
        }
        await AssertSupport(61, 1);
        await using var db = database.CreateDbContext();
        var totals = await db
            .TrafficHours.Where(h => h.Start == start)
            .Select(h => h.Totals)
            .SingleAsync(token);
        var cleanup = new PacketRetentionManager(database, new("01:00:00"));
        Assert.Equal(
            2,
            (
                await cleanup.CleanAsync(new(start + Duration.FromMinutes(90)), token)
            ).ReceptionsRemoved
        );
        Assert.Contains(
            "PrunedHours = 1",
            await AdminAsync(database, 0, ["recalculate", key, "--confirm", key], token)
        );
        Assert.Equal(
            totals,
            await db
                .TrafficHours.Where(h => h.Start == start)
                .Select(h => h.Totals)
                .SingleAsync(token)
        );
        await AssertSupport(62, 2);
    }

    [PgmqFact]
    public async Task Restricted_competing_witness_vetoes_selection_without_earning_credit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var candidate = AdvertSigningKey.Generate();
        var prefix = candidate.PublicKey[0];
        using var alternative = GenerateWithPrefixExcludingSecond(
            candidate.PublicKey[0],
            candidate.PublicKey[1]
        );
        using var advertiser = GenerateExcludingPrefix(prefix);
        using var restrictedObserver = GenerateExcludingPrefix(prefix);
        using var observer = GenerateExcludingPrefix(prefix);
        using var targetObserver = GenerateExcludingPrefix(prefix);
        var at = DateTimeOffset.UtcNow.AddHours(-2);

        await ReceiveAndProcessAsync(database, observer, SignedAdvert(candidate, at), at, token);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(alternative, at), at, token);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(advertiser, at), at, token);
        // The restricted reporter hears this advert before its exclusion. The
        // resulting hearing remains available as a veto but never earns credit.
        await ReceiveAndProcessAsync(
            database,
            restrictedObserver,
            SignedAdvertWithWideFirstHop(
                advertiser,
                at.AddSeconds(1),
                alternative.PublicKey.AsSpan(..2).ToArray()
            ),
            at.AddSeconds(1),
            token
        );
        var restrictedKey = Convert.ToHexStringLower(restrictedObserver.PublicKey.AsSpan());
        await AdminAsync(
            database,
            0,
            ["exclude", restrictedKey, "--confirm", restrictedKey],
            token
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithWideFirstHop(
                advertiser,
                at.AddSeconds(2),
                candidate.PublicKey.AsSpan(..2).ToArray()
            ),
            at.AddSeconds(2),
            token
        );
        var target = await ReceiveAndProcessAsync(
            database,
            targetObserver,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(3), [prefix]),
            at.AddSeconds(3),
            token
        );

        using var result = await ReadAssessmentAsync(database, target, token);
        var hop = Assert.Single(result.RootElement.GetProperty("Hops").EnumerateArray());
        Assert.Equal("Ambiguous", hop.GetProperty("Outcome").GetString());
        var candidates = hop.GetProperty("Candidates").EnumerateArray().ToArray();
        Assert.Equal(2, candidates.Length);
        var supported = candidates.Single(c =>
            c.GetProperty("PublicKey").GetString()
            == Convert.ToHexStringLower(candidate.PublicKey.AsSpan())
        );
        var veto = candidates.Single(c =>
            c.GetProperty("PublicKey").GetString()
            == Convert.ToHexStringLower(alternative.PublicKey.AsSpan())
        );
        Assert.Equal("Strong", supported.GetProperty("Confidence").GetString());
        Assert.NotEmpty(supported.GetProperty("Supports").EnumerateArray());
        Assert.False(supported.GetProperty("Selected").GetBoolean());
        Assert.Equal("Weak", veto.GetProperty("Confidence").GetString());
        Assert.Equal(0, veto.GetProperty("SupportCount").GetInt32());
        Assert.Empty(veto.GetProperty("Supports").EnumerateArray());
        Assert.False(veto.GetProperty("Selected").GetBoolean());
    }

    [PgmqFact]
    public async Task Identity_policy_cli_previews_excludes_and_restores_without_losing_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var relay = AdvertSigningKey.Generate();
        var key = Convert.ToHexStringLower(relay.PublicKey.AsSpan());
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(relay, at), at, token);
        await using var db = database.CreateDbContext();
        var traffic = new MeshTrafficReadManager(database);
        await db.PacketContents.ExecuteUpdateAsync(
            set => set.SetProperty(c => c.VerifiedAdvertKey, (string?)null),
            token
        );
        var from = Instant.FromDateTimeOffset(at.AddMinutes(-1));
        async Task<long> Count() =>
            (
                await traffic.ReadSummaryAsync(
                    new(new(from, from + Duration.FromHours(1), [], [], []), true),
                    token
                )
            ).ReceptionCount;
        Assert.Contains("Preview only", await AdminAsync(database, 0, ["exclude", key], token));
        await AdminAsync(database, 2, ["exclude", key[..4], "--confirm", key[..4]], token);
        await AdminAsync(database, 2, ["exclude", key, "--confirm", "cancel"], token);
        Assert.False(await db.IdentityPolicies.AnyAsync(token));
        Assert.Equal(1, await Count());
        Assert.Contains(
            "Rebuilt = 1",
            await AdminAsync(database, 0, ["exclude", key, "--confirm", key], token)
        );
        Assert.Equal(0, await Count());
        Assert.Equal(1, await db.MeshPacketReceptions.CountAsync(token));
        Assert.Equal(1, await db.ReceptionPathAssessments.CountAsync(token));
        Assert.False(await db.ObserverTrafficHours.AnyAsync(token));
        await AdminAsync(database, 0, ["include", key, "--confirm", key], token);
        Assert.Equal(1, await Count());
        Assert.True(await db.ObserverTrafficHours.AnyAsync(token));
    }
}
