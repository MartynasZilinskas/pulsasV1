using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Analytics;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Oversized_legacy_summaries_convert_once_and_unblock_quality()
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
        var stored = await ReadSnapshotTextAsync(database, id, token);
        using var document = JsonDocument.Parse(stored);
        var summary = document.RootElement.GetProperty("Summary");
        var key = summary
            .GetProperty("Hops")[0]
            .GetProperty("Candidates")[0]
            .GetProperty("PublicKey")
            .GetString()!;
        var legacy = LegacyPlain(summary, 30_000, key);
        Assert.True(legacy.Length > 4 * 1024 * 1024);
        var compact = LegacyCompact(summary, 60_000, key);
        Assert.True(compact.Length > 4 * 1024 * 1024);

        var window = new TrafficWindow(
            at - Duration.FromHours(1),
            at + Duration.FromHours(1),
            [],
            [],
            []
        );
        var hour = HistoryRetention.Hour(at);
        var compaction = new TrafficCompactionManager(database, new(), database.Policy);
        foreach (var (json, expected) in new[] { (legacy, "plain"), (compact, "compact") })
        {
            await ReplaceResultAsync(database, id, json, false, token);
            var pendingQuality = await new PathEvidenceManager(
                database,
                database.Policy
            ).ReadQualityAsync(window, token);
            Assert.Equal(1, Assert.Single(pendingQuality.Widths).Pending);
            Assert.Equal(
                Outcome.AwaitingProcessing,
                await compaction.CompactAsync(new(hour, hour + Duration.FromHours(2)), token)
            );
            await using (var db = database.CreateDbContext())
            {
                await db
                    .MeshPacketReceptions.Where(r => r.Id == id)
                    .ExecuteUpdateAsync(
                        update =>
                            update
                                .SetProperty(r => r.TrafficCompacted, true)
                                .SetProperty(r => r.AdvertRejectionProcessed, false),
                        token
                    );
            }
            var retention = new PacketRetentionManager(database, new("00:10:00"));
            var retained = await retention.CleanAsync(
                new IPacketRetentionManager.Run(SystemClock.Instance.GetCurrentInstant()),
                token
            );
            Assert.Equal(0, retained.ReceptionsRemoved);
            // The manual marker above models retention only. Undo it so conversion
            // is read from evidence instead of a stale compacted hour.
            await using (var db = database.CreateDbContext())
            {
                await TrafficCoverage.InvalidateAsync(
                    db.MeshPacketReceptions.Where(r => r.Id == id),
                    token
                );
            }

            await using (var db = database.CreateDbContext())
            {
                await PathAssessmentSummaryBackfill.ConvertAsync(db, token);
            }
            var converted = await ReadSnapshotTextAsync(database, id, token);
            Assert.True(
                converted.Length < 4000,
                $"{expected} summary stayed at {converted.Length} bytes."
            );
            Assert.DoesNotContain("\"Evidence\"", converted);
            Assert.DoesNotContain("\"ObservationId\"", converted);
            var quality = await new PathEvidenceManager(database, database.Policy).ReadQualityAsync(
                window,
                token
            );
            var width = Assert.Single(quality.Widths);
            Assert.Equal(0, width.Pending);
            var outcome = Enum.Parse<PathHopOutcome>(
                summary.GetProperty("Hops")[0].GetProperty("Outcome").GetString()!
            );
            Assert.Equal(
                1,
                outcome switch
                {
                    PathHopOutcome.Resolved => width.Resolved,
                    PathHopOutcome.Ambiguous => width.Ambiguous,
                    PathHopOutcome.Unresolved => width.Unresolved,
                    PathHopOutcome.PolicyExcluded => width.Excluded,
                    _ => width.Unknown,
                }
            );
            Assert.Equal(
                Outcome.Completed,
                await compaction.CompactAsync(new(hour, hour + Duration.FromHours(2)), token)
            );

            await ReplaceResultAsync(database, id, json, false, token);
            await using (var db = database.CreateDbContext())
            {
                await PathAssessmentSummaryBackfill.ConvertAsync(db, token);
                await PathAssessmentSummaryBackfill.ConvertAsync(db, token);
            }
            Assert.Equal(converted, await ReadSnapshotTextAsync(database, id, token));
        }
    }

    [PgmqFact]
    public async Task Interrupted_summary_conversion_resumes_without_reprocessing_pages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var ids = new List<Guid>();
        for (var i = 0; i < 21; i++)
        {
            using var key = AdvertSigningKey.Generate();
            var at = DateTimeOffset.UtcNow.AddMinutes(i);
            ids.Add(
                await ReceiveAndProcessAsync(database, observer, SignedAdvert(key, at), at, token)
            );
        }
        var last = ids[^1];
        await using (var db = database.CreateDbContext())
        {
            for (var i = 0; i < ids.Count; i++)
            {
                var result =
                    i == ids.Count - 1
                        ? """{"PathKind":"FloodHistory","Status":"Unresolved"}"""
                        : """{"PathKind":"FloodHistory","Status":"Unresolved","Hops":[]}""";
                await db
                    .ReceptionPathAssessments.Where(a => a.ReceptionId == ids[i])
                    .ExecuteUpdateAsync(
                        update =>
                            update
                                .SetProperty(a => a.Result, result)
                                .SetProperty(a => a.SummaryStored, false),
                        token
                    );
            }
        }

        await using (var db = database.CreateDbContext())
        {
            var error = await Assert.ThrowsAsync<JsonException>(() =>
                PathAssessmentSummaryBackfill.ConvertAsync(db, token)
            );
            Assert.Contains(last.ToString(), error.Message);
        }
        await using (var check = database.CreateDbContext())
        {
            Assert.Equal(
                20,
                await check.ReceptionPathAssessments.CountAsync(a => a.SummaryStored, token)
            );
            Assert.False(
                await check
                    .ReceptionPathAssessments.Where(a => a.ReceptionId == last)
                    .Select(a => a.SummaryStored)
                    .SingleAsync(token)
            );
        }
        var first = await ReadSnapshotTextAsync(database, ids[0], token);
        await using (var fix = database.CreateDbContext())
        {
            await fix
                .ReceptionPathAssessments.Where(a => a.ReceptionId == last)
                .ExecuteUpdateAsync(
                    update =>
                        update.SetProperty(
                            a => a.Result,
                            """{"PathKind":"FloodHistory","Status":"Unresolved","Hops":[]}"""
                        ),
                    token
                );
        }
        await using (var retry = database.CreateDbContext())
        {
            await PathAssessmentSummaryBackfill.ConvertAsync(retry, token);
        }
        await using (var verify = database.CreateDbContext())
        {
            Assert.Equal(
                21,
                await verify.ReceptionPathAssessments.CountAsync(a => a.SummaryStored, token)
            );
        }
        Assert.Equal(first, await ReadSnapshotTextAsync(database, ids[0], token));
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
    public async Task Deleting_a_witness_redacts_an_unconverted_compact_snapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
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
            await ReceiveAndProcessAsync(database, observer, SignedAdvert(key, at), at, token);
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
        var advertiserKey = Convert.ToHexStringLower(advertiser.PublicKey.AsSpan());
        var firstKey = Convert.ToHexStringLower(first.PublicKey.AsSpan());
        using (
            var document = JsonDocument.Parse(await ReadSnapshotTextAsync(database, target, token))
        )
        {
            await ReplaceResultAsync(
                database,
                target,
                LegacyCompactWithEdge(
                    document.RootElement.GetProperty("Summary"),
                    advertiserKey,
                    firstKey,
                    nameof(PathNeighbourSupportBasis.AdvertToUniqueFirstForwarder),
                    nameof(PathNeighbourSupportSide.Incoming),
                    1
                ),
                false,
                token
            );
        }

        var witnessKey = Convert.ToHexStringLower(witness.PublicKey.AsSpan());
        var preview = (await AdminAsync(database, 0, ["delete", witnessKey], token)).Split(
            "Preview = "
        )[1][..64];
        await AdminAsync(database, 0, ["delete", witnessKey, "--confirm", preview], token);

        var rewritten = await ReadSnapshotTextAsync(database, target, token);
        Assert.DoesNotContain("\"Evidence\"", rewritten);
        using var stored = JsonDocument.Parse(rewritten);
        Assert.Equal(2, stored.RootElement.GetProperty("Format").GetInt32());
        using var assessment = await ReadAssessmentAsync(database, target, token);
        var candidate = Assert.Single(
            Assert
                .Single(assessment.RootElement.GetProperty("Hops").EnumerateArray())
                .GetProperty("Candidates")
                .EnumerateArray()
        );
        Assert.Equal("Weak", candidate.GetProperty("Confidence").GetString());
        Assert.Equal(0, candidate.GetProperty("SupportCount").GetInt32());
        Assert.Empty(candidate.GetProperty("Supports").EnumerateArray());
        Assert.False(candidate.GetProperty("Selected").GetBoolean());
    }

    private static string LegacyCompactWithEdge(
        JsonElement summary,
        string fromKey,
        string toKey,
        string basis,
        string side,
        int count
    )
    {
        var root = JsonNode.Parse(summary.GetRawText())!.AsObject();
        root["Hops"]![0]!["Candidates"]![0]!["SupportCount"] = count;
        root["Hops"]![0]!["Candidates"]![0]!.AsObject().Remove("Supports");
        var evidence = new byte[count * 68];
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(evidence.AsSpan(i * 68 + 64), 0);
        }
        return new JsonObject
        {
            ["Format"] = 1,
            ["Summary"] = JsonNode.Parse(
                new JsonObject
                {
                    ["PathKind"] = root["PathKind"]!.DeepClone(),
                    ["Status"] = root["Status"]!.DeepClone(),
                    ["Hops"] = root["Hops"]!.DeepClone(),
                }.ToJsonString()
            ),
            ["Edges"] = new JsonArray(
                new JsonObject
                {
                    ["FromKey"] = fromKey,
                    ["ToKey"] = toKey,
                    ["Basis"] = basis,
                    ["Side"] = side,
                }
            ),
            ["Evidence"] = Convert.ToBase64String(evidence),
        }.ToJsonString();
    }

    private static async Task<int> ReplaceResultAsync(
        TestDatabase database,
        Guid id,
        string json,
        bool stored,
        CancellationToken token
    )
    {
        await using var db = database.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var changed = await db
            .ReceptionPathAssessments.Where(a => a.ReceptionId == id)
            .ExecuteUpdateAsync(
                update =>
                    update
                        .SetProperty(a => a.Result, json)
                        .SetProperty(a => a.SummaryStored, stored),
                token
            );
        // Real writers invalidate the compacted marker alongside the stored summary.
        await TrafficCoverage.InvalidateAsync(
            db.MeshPacketReceptions.Where(r => r.Id == id),
            token
        );
        await transaction.CommitAsync(token);
        return changed;
    }

    private static string LegacyPlain(JsonElement summary, int count, string candidateKey)
    {
        var root = JsonNode.Parse(summary.GetRawText())!.AsObject();
        var supports = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            supports.Add(
                new JsonObject
                {
                    ["ObservationId"] = Guid.NewGuid(),
                    ["SourcePacketId"] = Guid.NewGuid(),
                    ["SourceReceptionId"] = Guid.NewGuid(),
                    ["SourceContentId"] = Guid.NewGuid(),
                    ["FromKey"] = new string('e', 64),
                    ["ToKey"] = candidateKey,
                    ["Basis"] = "AdvertToObserver",
                    ["Side"] = "Incoming",
                }
            );
        }
        root["Hops"]![0]!["Candidates"]![0]!["Supports"] = supports;
        return root.ToJsonString();
    }

    private static string LegacyCompact(JsonElement summary, int count, string candidateKey) =>
        LegacyCompactWithEdge(
            summary,
            new string('e', 64),
            candidateKey,
            nameof(PathNeighbourSupportBasis.AdvertToObserver),
            nameof(PathNeighbourSupportSide.Incoming),
            count
        );
}
