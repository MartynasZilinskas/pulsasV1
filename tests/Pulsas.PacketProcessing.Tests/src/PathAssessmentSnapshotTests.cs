using System.Text.Json;
using System.Text.Json.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Paths;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class PathAssessmentSnapshotTests
{
    private const int Width = 2;

    [Fact]
    public void Roundtrip_preserves_hops_candidates_and_credits()
    {
        var result = Assessment();
        var json = PathAssessmentSnapshot.Write(result);
        Assert.DoesNotContain("\"Evidence\"", json);
        Assert.DoesNotContain("\"Edges\"", json);

        var summary = PathAssessmentSnapshot.Read(json, Width, ["aa", "bb", "cc"]);
        Assert.Equal(PathAssessmentKind.FloodHistory, summary.PathKind);
        Assert.Equal(PathAssessmentStatus.Partial, summary.Status);
        Assert.Equal([0, 1, 2], summary.Hops.Select(hop => hop.Position));
        Assert.All(summary.Hops, hop => Assert.Equal(Width, hop.Width));
        Assert.Equal(["aa", "bb", "cc"], summary.Hops.Select(hop => hop.Prefix));
        Assert.Equal(
            [PathHopOutcome.Resolved, PathHopOutcome.Ambiguous, PathHopOutcome.Unresolved],
            summary.Hops.Select(hop => hop.Outcome)
        );
        Assert.Equal(
            [9, 2, 4, 0],
            summary.Hops.SelectMany(hop => hop.Candidates).Select(c => c.SupportCount)
        );
        Assert.True(summary.Hops[0].Candidates[0].Selected);
        Assert.All(summary.Hops[1].Candidates.Concat(summary.Hops[2].Candidates), candidate =>
            Assert.False(candidate.Selected)
        );
        Assert.Equal(
            [PathCandidateReason.PrefixMatch],
            summary.Hops[2].Candidates[0].Reasons.ToArray()
        );

        AssertSame(result, PathAssessmentSnapshot.Restore(json, Width, ["aa", "bb", "cc"]));
    }

    [Fact]
    public void Ambiguous_hop_keeps_every_strong_candidate_unselected()
    {
        var keyA = new string('a', 64);
        var keyB = new string('b', 64);
        var keyC = "bb" + new string('c', 62);
        var result = new PathAssessmentResult(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Unresolved,
            [
                new(
                    0,
                    Width,
                    "bb",
                    PathHopOutcome.Ambiguous,
                    [
                        new(
                            Guid.NewGuid(),
                            keyB,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    keyA,
                                    keyB,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    3
                                ),
                            ]
                        ),
                        new(
                            Guid.NewGuid(),
                            keyC,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    keyA,
                                    keyC,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    4
                                ),
                            ]
                        ),
                    ]
                ),
            ]
        );

        var hop = Assert.Single(
            PathAssessmentSnapshot.Read(PathAssessmentSnapshot.Write(result), Width, ["bb"]).Hops
        );
        Assert.Equal(PathHopOutcome.Ambiguous, hop.Outcome);
        Assert.Equal([3, 4], hop.Candidates.Select(candidate => candidate.SupportCount));
        Assert.All(hop.Candidates, candidate => Assert.False(candidate.Selected));
        Assert.All(hop.Candidates, candidate =>
            Assert.Equal(PathCandidateConfidence.Strong, candidate.Confidence)
        );
        Assert.All(hop.Candidates, candidate =>
            Assert.DoesNotContain(PathCandidateReason.UniqueKnownPrefixMatch, candidate.Reasons)
        );
    }

    [Fact]
    public void Repeated_hops_store_identities_keys_and_credits_once()
    {
        var keyA = new string('a', 64);
        var keyB = new string('b', 64);
        var endpoint = new string('e', 64);
        var nodeA = Guid.NewGuid();
        var credit = new PathNeighbourSupport(
            endpoint,
            keyA,
            PathNeighbourSupportBasis.AdvertToObserver,
            PathNeighbourSupportSide.Incoming,
            5
        );
        var candidate = new PathCandidateAssessment(
            nodeA,
            keyA,
            PathCandidateConfidence.Strong,
            false,
            [
                PathCandidateReason.PrefixMatch,
                PathCandidateReason.UniqueKnownPrefixMatch,
                PathCandidateReason.NeighbourSupport,
            ],
            [credit]
        );
        var result = new PathAssessmentResult(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Unresolved,
            [
                new(0, Width, "aa", PathHopOutcome.Unresolved, [candidate]),
                new(
                    1,
                    Width,
                    "bb",
                    PathHopOutcome.Unresolved,
                    [candidate with { NodeId = Guid.NewGuid(), PublicKey = keyB, Supports = [] }]
                ),
                new(2, Width, "aa", PathHopOutcome.Unresolved, [candidate]),
            ]
        );

        var json = PathAssessmentSnapshot.Write(result);
        Assert.Equal(1, CountOccurrences(json, keyA));
        Assert.Equal(1, CountOccurrences(json, endpoint));
        Assert.Equal(1, CountOccurrences(json, nodeA.ToString()));
        Assert.Equal(1, CountOccurrences(json, "\"Count\":5"));

        var restored = PathAssessmentSnapshot.Restore(json, Width, ["aa", "bb", "aa"]);
        Assert.Equal(nodeA, restored.Hops[0].Candidates[0].NodeId);
        Assert.Equal(nodeA, restored.Hops[2].Candidates[0].NodeId);
        Assert.Equal(
            restored.Hops[0].Candidates[0].Supports.ToArray(),
            restored.Hops[2].Candidates[0].Supports.ToArray()
        );
        Assert.Equal(
            [5, 0, 5],
            restored.Hops.Select(hop => hop.Candidates[0].Supports.Sum(support => support.Count))
        );
    }

    [Fact]
    public void Malformed_snapshots_are_rejected()
    {
        var json = PathAssessmentSnapshot.Write(SingleHop());
        void Invalid(Action<JsonNode> mutate)
        {
            var root = JsonNode.Parse(json)!;
            mutate(root);
            Assert.Throws<JsonException>(() =>
                PathAssessmentSnapshot.Read(root.ToJsonString(), Width, ["aa"])
            );
        }

        Invalid(root => root["Format"] = 2);
        Invalid(root => root["Kind"] = 9);
        Invalid(root => root["Status"] = 9);
        Invalid(root => root["Hops"]![0]!["Outcome"] = 9);
        Invalid(root => root["Supports"]![0]!["Basis"] = 9);
        Invalid(root => root["Supports"]![0]!["Count"] = 0);
        Invalid(root => root["Supports"]![0]!["To"] = 99);
        Invalid(root => root["Supports"]![0]!["To"] = 1);
        Invalid(root => root["Hops"]![0]!["Candidates"]![0]!["Identity"] = 9);
        Invalid(root => root["Hops"]![0]!["Candidates"]![0]!["Incoming"] = new JsonArray(9));
        Invalid(root => root["Hops"]![0]!["Candidates"]![0]!["Incoming"] = new JsonArray(0, 0));
        Invalid(root => root["Hops"]![0]!["Selected"] = 1);
        Invalid(root =>
        {
            root["Hops"]![0]!["Candidates"]![0]!["Incoming"] = new JsonArray();
            root["Hops"]![0]!["Selected"] = 0;
        });
        Invalid(root => root["Hops"]![0]!["Candidates"]![0]!.AsObject().Remove("Incoming"));

        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(json, Width, null));
        Assert.Throws<JsonException>(() => PathAssessmentSnapshot.Read(json, Width, ["aa", "bb"]));
    }

    [Fact]
    public void Restore_exposes_historical_endpoints_and_deletion_does_not_promote()
    {
        var keyA = new string('a', 64);
        var keyC = "cc" + new string('c', 62);
        var observer = new string('e', 64);
        var endpoint = new string('f', 64);
        var nodeA = Guid.NewGuid();
        var nodeC = Guid.NewGuid();
        var result = new PathAssessmentResult(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Unresolved,
            [
                new(
                    0,
                    Width,
                    "aa",
                    PathHopOutcome.Ambiguous,
                    [
                        new(
                            nodeA,
                            keyA,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    observer,
                                    keyA,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    4
                                ),
                            ]
                        ),
                        new(
                            nodeC,
                            keyC,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    keyC,
                                    endpoint,
                                    PathNeighbourSupportBasis.AdvertToUniqueFirstForwarder,
                                    PathNeighbourSupportSide.Outgoing,
                                    3
                                ),
                            ]
                        ),
                    ]
                ),
            ]
        );

        var json = PathAssessmentSnapshot.Write(result);
        // Endpoints without a catalogue node are still stored once for deletion.
        Assert.Equal(1, CountOccurrences(json, observer));
        Assert.Equal(1, CountOccurrences(json, endpoint));

        var restored = PathAssessmentSnapshot.Restore(json, Width, ["aa"]);
        Assert.Equal(nodeA, restored.Hops[0].Candidates[0].NodeId);
        Assert.Equal(keyA, restored.Hops[0].Candidates[0].PublicKey);
        Assert.Equal(observer, restored.Hops[0].Candidates[0].Supports[0].FromKey);
        Assert.Equal(endpoint, restored.Hops[0].Candidates[1].Supports[0].ToKey);

        // Identity deletion drops one ambiguous candidate, its key and its credits. The
        // surviving candidate keeps its evidence but is never promoted to selected.
        var deleted = restored with
        {
            Hops =
            [
                restored.Hops[0] with
                {
                    Outcome = PathHopOutcome.Unresolved,
                    Candidates = [restored.Hops[0].Candidates[1]],
                },
            ],
        };
        var rewritten = PathAssessmentSnapshot.Write(deleted);
        Assert.Equal(0, CountOccurrences(rewritten, keyA));
        Assert.Equal(0, CountOccurrences(rewritten, observer));
        Assert.Equal(1, CountOccurrences(rewritten, keyC));
        Assert.Equal(1, CountOccurrences(rewritten, endpoint));

        var reread = PathAssessmentSnapshot.Restore(rewritten, Width, ["aa"]);
        var survivor = Assert.Single(reread.Hops[0].Candidates);
        Assert.Equal(nodeC, survivor.NodeId);
        Assert.Equal(PathHopOutcome.Unresolved, reread.Hops[0].Outcome);
        Assert.False(survivor.Selected);
        Assert.DoesNotContain(PathCandidateReason.UniqueKnownPrefixMatch, survivor.Reasons);
        Assert.Equal(PathCandidateConfidence.Strong, survivor.Confidence);
        Assert.Equal(endpoint, Assert.Single(survivor.Supports).ToKey);
    }

    [Fact]
    public void Realistic_snapshot_stays_small_and_does_not_grow_with_counts()
    {
        var prefixes = Enumerable.Range(0, 8).Select(i => new string((char)('a' + i), 2)).ToArray();
        var keys = prefixes.Select(prefix => prefix + new string('0', 62)).ToArray();
        var observers = prefixes.Select(prefix => prefix + new string('1', 62)).ToArray();
        var nodes = keys.Select(_ => Guid.NewGuid()).ToArray();

        var json = PathAssessmentSnapshot.Write(Realistic(5000, prefixes, keys, observers, nodes));
        Assert.True(json.Length < 16 * 1024, $"Snapshot is {json.Length} bytes.");
        Assert.DoesNotContain("\"Evidence\"", json);
        foreach (var key in keys.Concat(observers))
        {
            Assert.Equal(1, CountOccurrences(json, key));
        }

        var restored = PathAssessmentSnapshot.Restore(json, Width, prefixes);
        Assert.Equal(8, restored.Hops.Length);
        Assert.All(restored.Hops, hop =>
        {
            Assert.Equal(8, hop.Candidates.Length);
            Assert.All(hop.Candidates, candidate =>
            {
                Assert.Equal(5000, candidate.Supports.Sum(support => support.Count));
                Assert.Equal(PathCandidateConfidence.Strong, candidate.Confidence);
                Assert.False(candidate.Selected);
            });
        });

        var smaller = PathAssessmentSnapshot.Write(Realistic(1, prefixes, keys, observers, nodes));
        Assert.True(Math.Abs(json.Length - smaller.Length) < 64);
    }

    [Fact]
    public void Assessment_without_hops_requires_no_packet_prefixes()
    {
        var result = new PathAssessmentResult(
            PathAssessmentKind.TraceProgress,
            PathAssessmentStatus.UnsupportedTraceAssessment,
            []
        );
        var json = PathAssessmentSnapshot.Write(result);

        var summary = PathAssessmentSnapshot.Read(json, 1, null);
        Assert.Equal(PathAssessmentKind.TraceProgress, summary.PathKind);
        Assert.Equal(PathAssessmentStatus.UnsupportedTraceAssessment, summary.Status);
        Assert.Empty(summary.Hops);
        Assert.Empty(PathAssessmentSnapshot.Restore(json, 1, null).Hops);
    }

    private static PathAssessmentResult Assessment()
    {
        var keyA = new string('a', 64);
        var keyB = new string('b', 64);
        var keyC = "bb" + new string('c', 62);
        var keyD = "cc" + new string('d', 62);
        var observer = new string('e', 64);
        return new(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Partial,
            [
                new(
                    0,
                    Width,
                    "aa",
                    PathHopOutcome.Resolved,
                    [
                        new(
                            Guid.NewGuid(),
                            keyA,
                            PathCandidateConfidence.Strong,
                            true,
                            [
                                PathCandidateReason.PrefixMatch,
                                PathCandidateReason.UniqueKnownPrefixMatch,
                                PathCandidateReason.NeighbourSupport,
                            ],
                            [
                                new(
                                    observer,
                                    keyA,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    7
                                ),
                                new(
                                    keyA,
                                    keyB,
                                    PathNeighbourSupportBasis.AdvertToUniqueFirstForwarder,
                                    PathNeighbourSupportSide.Outgoing,
                                    2
                                ),
                            ]
                        ),
                    ]
                ),
                new(
                    1,
                    Width,
                    "bb",
                    PathHopOutcome.Ambiguous,
                    [
                        new(
                            Guid.NewGuid(),
                            keyB,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    keyA,
                                    keyB,
                                    PathNeighbourSupportBasis.AdvertToUniqueFirstForwarder,
                                    PathNeighbourSupportSide.Incoming,
                                    2
                                ),
                            ]
                        ),
                        new(
                            Guid.NewGuid(),
                            keyC,
                            PathCandidateConfidence.Strong,
                            false,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    keyA,
                                    keyC,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    4
                                ),
                            ]
                        ),
                    ]
                ),
                new(
                    2,
                    Width,
                    "cc",
                    PathHopOutcome.Unresolved,
                    [
                        new(
                            Guid.NewGuid(),
                            keyD,
                            PathCandidateConfidence.Weak,
                            false,
                            [PathCandidateReason.PrefixMatch],
                            []
                        ),
                    ]
                ),
            ]
        );
    }

    private static PathAssessmentResult SingleHop()
    {
        var key = new string('a', 64);
        var endpoint = new string('e', 64);
        return new(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Resolved,
            [
                new(
                    0,
                    Width,
                    "aa",
                    PathHopOutcome.Resolved,
                    [
                        new(
                            Guid.NewGuid(),
                            key,
                            PathCandidateConfidence.Strong,
                            true,
                            [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                            [
                                new(
                                    endpoint,
                                    key,
                                    PathNeighbourSupportBasis.AdvertToObserver,
                                    PathNeighbourSupportSide.Incoming,
                                    100
                                ),
                            ]
                        ),
                    ]
                ),
            ]
        );
    }

    private static PathAssessmentResult Realistic(
        int count,
        string[] prefixes,
        string[] keys,
        string[] observers,
        Guid[] nodes
    )
    {
        var candidates = keys.Select(
                (key, index) =>
                    new PathCandidateAssessment(
                        nodes[index],
                        key,
                        PathCandidateConfidence.Strong,
                        false,
                        [PathCandidateReason.PrefixMatch, PathCandidateReason.NeighbourSupport],
                        [
                            new(
                                observers[index],
                                key,
                                PathNeighbourSupportBasis.AdvertToObserver,
                                PathNeighbourSupportSide.Incoming,
                                count
                            ),
                        ]
                    )
            )
            .ToArray();
        return new(
            PathAssessmentKind.FloodHistory,
            PathAssessmentStatus.Unresolved,
            [
                .. prefixes.Select(
                    (prefix, position) =>
                        new PathHopAssessment(
                            position,
                            Width,
                            prefix,
                            PathHopOutcome.Ambiguous,
                            [.. candidates]
                        )
                ),
            ]
        );
    }

    private static void AssertSame(PathAssessmentResult expected, PathAssessmentResult actual)
    {
        Assert.Equal(expected.PathKind, actual.PathKind);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.Hops.Length, actual.Hops.Length);
        for (var hop = 0; hop < expected.Hops.Length; hop++)
        {
            var expectedHop = expected.Hops[hop];
            var actualHop = actual.Hops[hop];
            Assert.Equal(expectedHop.Position, actualHop.Position);
            Assert.Equal(expectedHop.Width, actualHop.Width);
            Assert.Equal(expectedHop.Prefix, actualHop.Prefix);
            Assert.Equal(expectedHop.Outcome, actualHop.Outcome);
            Assert.Equal(expectedHop.Candidates.Length, actualHop.Candidates.Length);
            for (var candidate = 0; candidate < expectedHop.Candidates.Length; candidate++)
            {
                var expectedCandidate = expectedHop.Candidates[candidate];
                var actualCandidate = actualHop.Candidates[candidate];
                Assert.Equal(expectedCandidate.NodeId, actualCandidate.NodeId);
                Assert.Equal(expectedCandidate.PublicKey, actualCandidate.PublicKey);
                Assert.Equal(expectedCandidate.Confidence, actualCandidate.Confidence);
                Assert.Equal(expectedCandidate.Selected, actualCandidate.Selected);
                Assert.Equal(
                    expectedCandidate.Reasons.ToArray(),
                    actualCandidate.Reasons.ToArray()
                );
                Assert.Equal(
                    expectedCandidate.Supports.ToArray(),
                    actualCandidate.Supports.ToArray()
                );
            }
        }
    }

    private static int CountOccurrences(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;
}
