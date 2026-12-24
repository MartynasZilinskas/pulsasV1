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
    public void Read_keeps_exact_counts_and_archive_keeps_ordered_provenance(int count)
    {
        var result = Assessment(count);
        var legacy = JsonSerializer.Serialize(result);
        var json = PathAssessmentSnapshot.Write(result);
        if (count < 2)
        {
            Assert.Equal(legacy, json);
        }
        else
        {
            Assert.True(json.Length < legacy.Length / 4);
        }
        Assert.Equal(legacy, JsonSerializer.Serialize(PathAssessmentSnapshot.Restore(json)));
        foreach (var stored in new[] { json, legacy })
        {
            var summary = PathAssessmentSnapshot.Read(stored);
            var hop = Assert.Single(summary.Hops);
            Assert.Equal([count, 0, count], hop.Candidates.Select(c => c.SupportCount));
            Assert.True(hop.Candidates[0].Selected);
            var credit = Assert.Single(ResolvedHopProjection.Select(Guid.NewGuid(), summary));
            Assert.Equal(hop.Candidates[0].NodeId, credit.NodeId);
        }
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
            JsonSerializer.Serialize(result),
            JsonSerializer.Serialize(PathAssessmentSnapshot.Restore(reordered))
        );
    }

    [Fact]
    public void Bad_format_counts_or_provenance_fail_the_snapshot()
    {
        var json = PathAssessmentSnapshot.Write(Assessment(100));
        var root = JsonNode.Parse(json)!;
        root["Format"] = 999;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!["SupportCount"] = 101;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root["Summary"]!["Hops"]![0]!["Candidates"]![0]!["SupportCount"] = 99;
        root["Summary"]!["Hops"]![0]!["Candidates"]![1]!["SupportCount"] = 1;
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
        root = JsonNode.Parse(json)!;
        var data = Convert.FromBase64String(root["Evidence"]!.GetValue<string>());
        data[^1] = 255;
        root["Evidence"] = Convert.ToBase64String(data);
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(root.ToJsonString()));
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
            [
                .. Enumerable
                    .Range(0, count)
                    .Select(i => new PathNeighbourSupport(
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        Guid.NewGuid(),
                        i % 2 == 0 ? other : key,
                        i % 2 == 0 ? key : other,
                        (PathNeighbourSupportBasis)(i % 2),
                        (PathNeighbourSupportSide)(i % 2)
                    )),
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
}
