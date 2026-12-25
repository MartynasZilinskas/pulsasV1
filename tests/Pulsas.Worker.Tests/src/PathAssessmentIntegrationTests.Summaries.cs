using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Analytics;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Oversized_stored_snapshot_is_counted_by_quality_without_conversion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var node = AdvertSigningKey.Generate();
        database.Policy = new(1);
        var at = Instant.FromUtc(2026, 11, 12, 10, 0);
        var stamp = at.ToDateTimeOffset();
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(node, stamp), stamp, token);
        var id = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1, 2],
                    [node.PublicKey[0]],
                    1
                )
            ),
            stamp.AddSeconds(1),
            token
        );
        var snapshot = await ReadSnapshotTextAsync(database, id, token);
        using (var document = JsonDocument.Parse(snapshot))
        {
            Assert.Equal(3, document.RootElement.GetProperty("Format").GetInt32());
            Assert.Equal("FloodHistory", document.RootElement.GetProperty("Kind").GetString());
            Assert.Equal("Resolved", document.RootElement.GetProperty("Status").GetString());
            Assert.DoesNotContain("\"Evidence\"", snapshot);
            Assert.DoesNotContain("\"ObservationId\"", snapshot);
        }

        // The compact format no longer grows with history, but a stored row can still
        // exceed the bounded Gateway read. Quality must count it rather than skip it.
        const int maximumBytes = 4 * 1024 * 1024;
        var prefix = snapshot[..^1] + ", \"padding\": \"";
        const string suffix = "\"}";
        var paddingBytes = maximumBytes - Encoding.UTF8.GetByteCount(prefix + suffix) + 1;
        var padding = new string('é', paddingBytes / 2) + new string('a', paddingBytes % 2);
        var oversized = prefix + padding + suffix;
        Assert.True(Encoding.UTF8.GetByteCount(oversized) > maximumBytes);
        await ReplaceResultAsync(database, id, oversized, token);

        var window = new TrafficWindow(
            at - Duration.FromHours(1),
            at + Duration.FromHours(1),
            [],
            [],
            []
        );
        var quality = await new PathEvidenceManager(database, database.Policy).ReadQualityAsync(
            window,
            token
        );
        var width = Assert.Single(quality.Widths);
        Assert.Equal(0, width.Pending);
        Assert.Equal(1, width.Resolved);
        Assert.True(
            Encoding.UTF8.GetByteCount(await ReadSnapshotTextAsync(database, id, token))
                > maximumBytes
        );
    }

    [PgmqFact]
    public async Task Missing_assessment_stays_pending_and_rebuild_leaves_it_unprojected()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var node = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await ReceiveAndProcessAsync(database, observer, SignedAdvert(node, at), at, token);

        // Only ingestion is processed, so the reception exists without a saved assessment.
        var receptionId = Guid.CreateVersion7();
        await ReceiveAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.RawCustom,
                    [1, 2],
                    [node.PublicKey[0]],
                    1
                )
            ),
            receptionId,
            at.AddSeconds(1),
            token
        );
        await using (var db = database.CreateDbContext())
        {
            Assert.True(
                await CreateProcessor(database, db)
                    .ProcessNextAsync(database.Options.IngestionQueue, token)
            );
        }
        var center = Instant.FromDateTimeOffset(at.AddSeconds(1));
        var window = new TrafficWindow(
            center - Duration.FromMinutes(1),
            center + Duration.FromMinutes(1),
            [],
            [],
            []
        );
        var quality = await new PathEvidenceManager(database, database.Policy).ReadQualityAsync(
            window,
            token
        );
        var width = Assert.Single(quality.Widths);
        Assert.Equal(1, width.Pending);
        Assert.Equal(0, width.Resolved);

        await using (var db = database.CreateDbContext())
        {
            await ResolvedHopProjection.RebuildAsync(db, token);
            Assert.False(
                await db.ReceptionPathAssessments.AnyAsync(
                    row => row.ReceptionId == receptionId,
                    token
                )
            );
            Assert.False(
                await db.ResolvedHops.AnyAsync(row => row.ReceptionId == receptionId, token)
            );
        }
    }

    [PgmqFact]
    public async Task Explicit_rebuild_projects_only_strong_selected_hops_from_packet_data()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var isolated = AdvertSigningKey.Generate();
        using var witness = GenerateExcludingPrefix(observer.PublicKey[0]);
        using var other = GenerateExcludingPrefix(observer.PublicKey[0], witness.PublicKey[0]);
        using var advertiser = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0]
        );
        using var first = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0],
            advertiser.PublicKey[0]
        );
        using var second = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0],
            advertiser.PublicKey[0],
            first.PublicKey[0]
        );
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var key in new[] { advertiser, first, second })
        {
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(key, at), at, token);
        }
        // The witness proves advertiser -> first and another reporter proves first -> second.
        await ReceiveAndProcessAsync(
            database,
            witness,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(1), [first.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            other,
            SignedAdvertWithFirstHop(first, at.AddSeconds(1), [second.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        var resolvedId = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(
                advertiser,
                at.AddSeconds(2),
                [first.PublicKey[0], second.PublicKey[0]]
            ),
            at.AddSeconds(2),
            token
        );
        var weakId = await ReceiveAndProcessAsync(
            database,
            isolated,
            PacketWithDistinctPayloadPath([first.PublicKey[0]]),
            at.AddSeconds(3),
            token
        );

        // The policy's one-byte width makes each recorded hop prefix the first key byte.
        var firstPrefix = Convert.ToHexStringLower(first.PublicKey.AsSpan(..1));
        var secondPrefix = Convert.ToHexStringLower(second.PublicKey.AsSpan(..1));
        using (var before = await ReadAssessmentAsync(database, resolvedId, token))
        {
            var hops = before.RootElement.GetProperty("Hops").EnumerateArray().ToArray();
            Assert.Equal(2, hops.Length);
            Assert.Equal(firstPrefix, hops[0].GetProperty("Prefix").GetString());
            Assert.Equal(secondPrefix, hops[1].GetProperty("Prefix").GetString());
            Assert.All(hops, hop => Assert.Equal(1, hop.GetProperty("Width").GetInt32()));
            Assert.All(hops, hop =>
                Assert.Equal("Resolved", hop.GetProperty("Outcome").GetString())
            );
            using var weak = await ReadAssessmentAsync(database, weakId, token);
            var candidate = Assert.Single(
                Assert
                    .Single(weak.RootElement.GetProperty("Hops").EnumerateArray())
                    .GetProperty("Candidates")
                    .EnumerateArray()
            );
            Assert.False(candidate.GetProperty("Selected").GetBoolean());
            Assert.Equal("Weak", candidate.GetProperty("Confidence").GetString());
        }
        var immutable = await ReadSnapshotTextAsync(database, resolvedId, token);

        await using var db = database.CreateDbContext();
        var packets = await db
            .MeshPacketReceptions.Where(row => row.Id == resolvedId || row.Id == weakId)
            .OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.Packet!.PathPrefixWidth,
                row.Packet.PathPrefixes,
            })
            .ToDictionaryAsync(row => row.Id, token);
        Assert.Equal((short)1, packets[resolvedId].PathPrefixWidth);
        Assert.Equal(new[] { firstPrefix, secondPrefix }, packets[resolvedId].PathPrefixes);
        Assert.Equal((short)1, packets[weakId].PathPrefixWidth);
        Assert.Equal(new[] { firstPrefix }, packets[weakId].PathPrefixes);

        await db.ResolvedHops.ExecuteDeleteAsync(token);
        await ResolvedHopProjection.RebuildAsync(db, token);
        var firstNode = await db
            .MeshNodes.Where(node => node.PublicKey == first.PublicKey.ToArray())
            .Select(node => node.Id)
            .SingleAsync(token);
        var secondNode = await db
            .MeshNodes.Where(node => node.PublicKey == second.PublicKey.ToArray())
            .Select(node => node.Id)
            .SingleAsync(token);
        var projected = await db
            .ResolvedHops.Where(row => row.ReceptionId == resolvedId || row.ReceptionId == weakId)
            .OrderBy(row => row.ReceptionId)
            .ThenBy(row => row.Position)
            .Select(row => new
            {
                row.ReceptionId,
                row.Position,
                row.NodeId,
            })
            .ToArrayAsync(token);
        Assert.Equal(
            new[]
            {
                new
                {
                    ReceptionId = resolvedId,
                    Position = (short)0,
                    NodeId = firstNode,
                },
                new
                {
                    ReceptionId = resolvedId,
                    Position = (short)1,
                    NodeId = secondNode,
                },
            },
            projected
        );

        // A second explicit repair is idempotent and leaves the stored snapshot unchanged.
        await ResolvedHopProjection.RebuildAsync(db, token);
        Assert.Equal(
            new[]
            {
                new
                {
                    ReceptionId = resolvedId,
                    Position = (short)0,
                    NodeId = firstNode,
                },
                new
                {
                    ReceptionId = resolvedId,
                    Position = (short)1,
                    NodeId = secondNode,
                },
            },
            await db
                .ResolvedHops.Where(row =>
                    row.ReceptionId == resolvedId || row.ReceptionId == weakId
                )
                .OrderBy(row => row.ReceptionId)
                .ThenBy(row => row.Position)
                .Select(row => new
                {
                    row.ReceptionId,
                    row.Position,
                    row.NodeId,
                })
                .ToArrayAsync(token)
        );
        Assert.Equal(immutable, await ReadSnapshotTextAsync(database, resolvedId, token));
    }

    [PgmqFact]
    public async Task Deleting_a_forwarded_witness_removes_only_its_directional_counts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var witness = GenerateExcludingPrefix(observer.PublicKey[0]);
        using var other = GenerateExcludingPrefix(observer.PublicKey[0], witness.PublicKey[0]);
        using var advertiser = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0]
        );
        using var first = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0],
            advertiser.PublicKey[0]
        );
        using var second = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            other.PublicKey[0],
            advertiser.PublicKey[0],
            first.PublicKey[0]
        );
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var key in new[] { advertiser, first, second })
        {
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(key, at), at, token);
        }
        // witness reports advertiser -> first, another reporter proves first -> second.
        await ReceiveAndProcessAsync(
            database,
            witness,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(1), [first.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        await ReceiveAndProcessAsync(
            database,
            other,
            SignedAdvertWithFirstHop(first, at.AddSeconds(1), [second.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        var target = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(
                advertiser,
                at.AddSeconds(2),
                [first.PublicKey[0], second.PublicKey[0]]
            ),
            at.AddSeconds(2),
            token
        );
        var advertiserKey = Convert.ToHexStringLower(advertiser.PublicKey.AsSpan());
        var firstKey = Convert.ToHexStringLower(first.PublicKey.AsSpan());
        using (var before = await ReadAssessmentAsync(database, target, token))
        {
            var supports = before
                .RootElement.GetProperty("Hops")[0]
                .GetProperty("Candidates")[0]
                .GetProperty("Supports")
                .EnumerateArray()
                .ToArray();
            Assert.Contains(supports, support =>
                support.GetProperty("FromKey").GetString() == advertiserKey
                && support.GetProperty("ToKey").GetString() == firstKey
                && support.GetProperty("Basis").GetString() == "AdvertToUniqueFirstForwarder"
            );
            Assert.Contains(supports, support =>
                support.GetProperty("FromKey").GetString() == firstKey
                && support.GetProperty("Basis").GetString() == "AdvertToUniqueFirstForwarder"
            );
        }

        var witnessKey = Convert.ToHexStringLower(witness.PublicKey.AsSpan());
        var preview = (await AdminAsync(database, 0, ["delete", witnessKey], token)).Split(
            "Preview = "
        )[1][..64];
        await AdminAsync(database, 0, ["delete", witnessKey, "--confirm", preview], token);

        using var after = await ReadAssessmentAsync(database, target, token);
        var hop = after.RootElement.GetProperty("Hops")[0];
        Assert.Equal("Resolved", hop.GetProperty("Outcome").GetString());
        var candidate = Assert.Single(hop.GetProperty("Candidates").EnumerateArray());
        Assert.Equal(firstKey, candidate.GetProperty("PublicKey").GetString());
        var remaining = candidate.GetProperty("Supports").EnumerateArray().ToArray();
        Assert.DoesNotContain(remaining, support =>
            support.GetProperty("FromKey").GetString() == advertiserKey
        );
        Assert.Contains(remaining, support =>
            support.GetProperty("FromKey").GetString() == firstKey
            && support.GetProperty("Count").GetInt32() == 1
        );
    }

    [PgmqFact]
    public async Task Deleting_the_only_witness_downgrades_the_candidate_without_conversion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        using var catalogue = AdvertSigningKey.Generate();
        using var witness = GenerateExcludingPrefix(observer.PublicKey[0]);
        using var advertiser = GenerateExcludingPrefix(observer.PublicKey[0], witness.PublicKey[0]);
        using var first = GenerateExcludingPrefix(
            observer.PublicKey[0],
            witness.PublicKey[0],
            advertiser.PublicKey[0]
        );
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var key in new[] { advertiser, first })
        {
            await ReceiveAndProcessAsync(database, catalogue, SignedAdvert(key, at), at, token);
        }
        await ReceiveAndProcessAsync(
            database,
            witness,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(1), [first.PublicKey[0]]),
            at.AddSeconds(1),
            token
        );
        var target = await ReceiveAndProcessAsync(
            database,
            observer,
            SignedAdvertWithFirstHop(advertiser, at.AddSeconds(2), [first.PublicKey[0]]),
            at.AddSeconds(2),
            token
        );
        using (var before = await ReadAssessmentAsync(database, target, token))
        {
            Assert.Equal(
                "Resolved",
                Assert
                    .Single(before.RootElement.GetProperty("Hops").EnumerateArray())
                    .GetProperty("Outcome")
                    .GetString()
            );
        }
        var witnessKey = Convert.ToHexStringLower(witness.PublicKey.AsSpan());
        var preview = (await AdminAsync(database, 0, ["delete", witnessKey], token)).Split(
            "Preview = "
        )[1][..64];
        await AdminAsync(database, 0, ["delete", witnessKey, "--confirm", preview], token);

        // The stored snapshot is rewritten in the current compact format; no surviving
        // alternative gains the removed selection.
        var rewritten = await ReadSnapshotTextAsync(database, target, token);
        using (var stored = JsonDocument.Parse(rewritten))
        {
            Assert.Equal(3, stored.RootElement.GetProperty("Format").GetInt32());
            Assert.DoesNotContain("\"Evidence\"", rewritten);
            Assert.Equal("Unresolved", stored.RootElement.GetProperty("Status").GetString());
            var storedHop = Assert.Single(stored.RootElement.GetProperty("Hops").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, storedHop.GetProperty("Selected").ValueKind);
            // No surviving alternative gains the removed selection or its directed credit.
            var candidate = Assert.Single(storedHop.GetProperty("Candidates").EnumerateArray());
            Assert.Empty(candidate.GetProperty("Incoming").EnumerateArray());
            Assert.Empty(candidate.GetProperty("Outgoing").EnumerateArray());
        }
        await using var db = database.CreateDbContext();
        Assert.False(await db.ResolvedHops.AnyAsync(row => row.ReceptionId == target, token));
        using var assessment = await ReadAssessmentAsync(database, target, token);
        var evaluated = Assert.Single(
            Assert
                .Single(assessment.RootElement.GetProperty("Hops").EnumerateArray())
                .GetProperty("Candidates")
                .EnumerateArray()
        );
        Assert.Equal("Weak", evaluated.GetProperty("Confidence").GetString());
        Assert.Equal(0, evaluated.GetProperty("SupportCount").GetInt32());
        Assert.Empty(evaluated.GetProperty("Supports").EnumerateArray());
        Assert.False(evaluated.GetProperty("Selected").GetBoolean());
    }

    private static async Task<int> ReplaceResultAsync(
        TestDatabase database,
        Guid id,
        string json,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var changed = await db
            .ReceptionPathAssessments.Where(a => a.ReceptionId == id)
            .ExecuteUpdateAsync(update => update.SetProperty(a => a.Result, json), token);
        // Real writers invalidate the compacted marker alongside the stored summary.
        await TrafficCoverage.InvalidateAsync(
            db.MeshPacketReceptions.Where(r => r.Id == id),
            token
        );
        await transaction.CommitAsync(token);
        return changed;
    }
}
