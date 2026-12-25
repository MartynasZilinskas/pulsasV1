using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Paths;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class PathAssessmentSnapshotTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5000)]
    public void New_snapshots_keep_exact_counts_without_storing_history(int count)
    {
        var result = Assessment(count);
        var json = PathAssessmentSnapshot.Write(result);
        Assert.DoesNotContain("\"Evidence\"", json);
        Assert.DoesNotContain("\"Edges\"", json);
        Assert.True(json.Length < 2000);

        var summary = PathAssessmentSnapshot.Read(json);
        var hop = Assert.Single(summary.Hops);
        Assert.Equal([count, 0, count], hop.Candidates.Select(c => c.SupportCount));
        Assert.True(hop.Candidates[0].Selected);
        var credit = Assert.Single(ResolvedHopProjection.Select(Guid.NewGuid(), summary));
        Assert.Equal(hop.Candidates[0].NodeId, credit.NodeId);
        Assert.Equal(
            result.Hops[0].Candidates[0].Supports.ToArray(),
            summary.Hops[0].Candidates[0].Supports.ToArray()
        );
    }

    [Fact]
    public void Legacy_compact_snapshots_are_converted_without_the_archive()
    {
        var (legacy, expected) = LegacyCompact(5000);
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(legacy));

        var converted = PathAssessmentSnapshot.ConvertToSummary(legacy);
        Assert.DoesNotContain("\"Evidence\"", converted);
        var reread = PathAssessmentSnapshot.Read(converted);
        Assert.Equal(
            expected.Hops[0].Candidates[0].Supports.Sum(s => s.Count),
            reread.Hops[0].Candidates[0].SupportCount
        );
        Assert.Equal(
            expected.Hops[0].Candidates[0].Supports.ToArray(),
            reread.Hops[0].Candidates[0].Supports.ToArray()
        );
    }

    [Fact]
    public void Plain_legacy_snapshots_aggregate_inline_supports()
    {
        var legacy = PlainLegacy(5000);
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(legacy));

        var converted = PathAssessmentSnapshot.ConvertToSummary(legacy);
        Assert.True(converted.Length < legacy.Length / 100);
        var summary = PathAssessmentSnapshot.Read(converted);
        var support = Assert.Single(summary.Hops[0].Candidates[0].Supports);
        Assert.Equal(5000, support.Count);
        Assert.Equal(5000, summary.Hops[0].Candidates[0].SupportCount);
    }

    [Fact]
    public void Only_resolved_flood_positions_with_strong_selections_count()
    {
        var summary = PathAssessmentSnapshot.Summarize(Assessment(1));
        var hop = Assert.Single(summary.Hops);
        var candidate = hop.Candidates[0];
        var id = Guid.NewGuid();
        var partial = summary with
        {
            Status = PathAssessmentStatus.Partial,
            Hops =
            [
                hop,
                hop with
                {
                    Position = 1,
                    Outcome = PathHopOutcome.Ambiguous,
                },
                hop with
                {
                    Position = 2,
                    Candidates = [candidate with { Selected = false }],
                },
                hop with
                {
                    Position = 3,
                    Candidates = [candidate with { Confidence = PathCandidateConfidence.Weak }],
                },
                hop with
                {
                    Position = 4,
                },
                hop with
                {
                    Position = 5,
                    Width = 4,
                },
            ],
        };
        Assert.Equal(
            [0, 4],
            ResolvedHopProjection.Select(id, partial).Select(h => (int)h.Position)
        );
        Assert.Empty(
            ResolvedHopProjection.Select(
                id,
                partial with
                {
                    PathKind = PathAssessmentKind.DirectRemainingRoute,
                }
            )
        );
        Assert.Empty(
            ResolvedHopProjection.Select(
                id,
                partial with
                {
                    PathKind = PathAssessmentKind.TraceProgress,
                }
            )
        );
        Assert.Empty(
            ResolvedHopProjection.Select(
                id,
                partial with
                {
                    Status = PathAssessmentStatus.PolicyExcluded,
                }
            )
        );
    }

    [Fact]
    public void Compact_snapshots_can_be_read_after_jsonb_reorders_the_fields()
    {
        var result = Assessment(100);
        var json = PathAssessmentSnapshot.Write(result);
        using var document = JsonDocument.Parse(json);
        var reordered = JsonSerializer.Serialize(
            document.RootElement.EnumerateObject().Reverse().ToDictionary(p => p.Name, p => p.Value)
        );
        Assert.Equal(PathAssessmentStatus.Resolved, PathAssessmentSnapshot.Read(reordered).Status);
        Assert.Equal(
            result.Hops[0].Candidates[0].Supports.ToArray(),
            PathAssessmentSnapshot.Restore(reordered).Hops[0].Candidates[0].Supports.ToArray()
        );
    }

    [Fact]
    public void Bad_format_counts_or_supports_fail_the_snapshot()
    {
        var json = PathAssessmentSnapshot.Write(Assessment(100));
        var root = JsonNode.Parse(json)!;
        root["Format"] = 999;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!["SupportCount"] = 101;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!["Supports"]![0]!["Count"] = 0;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!.AsObject().Remove("Supports");
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!["Supports"]![0]!["ToKey"] = new string(
            'b',
            64
        );
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
    }

    [Fact]
    public void Malformed_legacy_compact_evidence_fails_closed()
    {
        var (legacy, _) = LegacyCompact(10);
        var root = JsonNode.Parse(legacy)!;
        var evidence = Convert.FromBase64String(root["Evidence"]!.GetValue<string>());
        evidence[^1] = 255;
        root["Evidence"] = Convert.ToBase64String(evidence);
        Assert.Throws<JsonException>(() =>
            PathAssessmentSnapshot.ConvertToSummary(root.ToJsonString())
        );
    }

    private static PathAssessmentResult Assessment(int count)
    {
        var key = new string('a', 64);
        var other = new string('b', 64);
        var candidate = new PathCandidateAssessment(
            Guid.NewGuid(),
            key,
            PathCandidateConfidence.Strong,
            true,
            [PathCandidateReason.NeighbourSupport],
            count == 0
                ? []
                :
                [
                    new(
                        other,
                        key,
                        PathNeighbourSupportBasis.AdvertToObserver,
                        PathNeighbourSupportSide.Incoming,
                        count
                    ),
                ]
        );
        return new(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Resolved,
            [
                new(
                    0,
                    1,
                    "aa",
                    PathHopOutcome.Resolved,
                    [
                        candidate,
                        candidate with
                        {
                            PublicKey = other,
                            Supports = [],
                            Selected = false,
                        },
                        candidate with
                        {
                            Selected = false,
                        },
                    ]
                ),
            ]
        );
    }

    private static (string Json, PathAssessmentResult Result) LegacyCompact(int count)
    {
        var key = new string('a', 64);
        var other = new string('b', 64);
        var edges = new object[]
        {
            new
            {
                FromKey = other,
                ToKey = key,
                Basis = nameof(PathNeighbourSupportBasis.AdvertToObserver),
                Side = nameof(PathNeighbourSupportSide.Incoming),
            },
        };
        var evidence = new byte[count * 68];
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(evidence.AsSpan(i * 68 + 64), 0);
        }
        var candidate = new
        {
            NodeId = Guid.NewGuid(),
            PublicKey = key,
            Confidence = nameof(PathCandidateConfidence.Strong),
            Selected = true,
            Reasons = new[] { nameof(PathCandidateReason.NeighbourSupport) },
            SupportCount = count,
        };
        var summary = new
        {
            PathKind = nameof(PathAssessmentKind.FloodHistory),
            Status = nameof(PathAssessmentStatus.Resolved),
            Hops = new[]
            {
                new
                {
                    Position = 0,
                    Width = 1,
                    Prefix = "aa",
                    Outcome = nameof(PathHopOutcome.Resolved),
                    Candidates = new[] { candidate },
                },
            },
        };
        var json = JsonSerializer.Serialize(
            new
            {
                Format = 1,
                Summary = summary,
                Edges = edges,
                Evidence = Convert.ToBase64String(evidence),
            }
        );
        var result = new PathAssessmentResult(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Resolved,
            [
                new(
                    0,
                    1,
                    "aa",
                    PathHopOutcome.Resolved,
                    [
                        new(
                            candidate.NodeId,
                            key,
                            PathCandidateConfidence.Strong,
                            true,
                            [PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    other,
                                    key,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    count
                                ),
                            ]
                        ),
                    ]
                ),
            ]
        );
        return (json, result);
    }

    private static string PlainLegacy(int count)
    {
        var key = new string('a', 64);
        var other = new string('b', 64);
        var supports = string.Join(
            ",",
            Enumerable.Repeat(
                $$"""{"ObservationId":"{{Guid.NewGuid()}}","SourcePacketId":"{{Guid.NewGuid()}}","SourceReceptionId":"{{Guid.NewGuid()}}","SourceContentId":"{{Guid.NewGuid()}}","FromKey":"{{other}}","ToKey":"{{key}}","Basis":"AdvertToObserver","Side":"Incoming"}""",
                count
            )
        );
        return $$"""
            {"PathKind":"FloodHistory","Status":"Resolved","Hops":[{"Position":0,"Width":1,"Prefix":"aa","Outcome":"Resolved","Candidates":[{"NodeId":"{{Guid.NewGuid()}}","PublicKey":"{{key}}","Confidence":"Strong","Selected":true,"Reasons":["NeighbourSupport"],"Supports":[{{supports}}]}]}]}
            """;
    }
}
