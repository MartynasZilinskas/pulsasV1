using System.Collections.Immutable;
using System.Text.Json;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Compact storage for one assessment. The packet owns the path width and prefixes, so
// only the result of each hop position is stored. Candidate identities, public keys and
// aggregated directed credits are stored once per assessment and referenced by index;
// repeated hops and shared endpoints never repeat their keys or counts, and individual
// supporting observations are never retained.
internal static class PathAssessmentSnapshot
{
    private const int CurrentFormat = 3;
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private record Snapshot(
        int Format,
        PathAssessmentKind Kind,
        PathAssessmentStatus Status,
        string[] Keys,
        Identity[] Identities,
        Support[] Supports,
        Hop[] Hops
    );

    private record Identity(Guid Id, int Key);

    private record Support(int From, int To, PathNeighbourSupportBasis Basis, int Count);

    private record Hop(PathHopOutcome Outcome, bool Unique, int? Selected, Candidate[] Candidates);

    // Side is implied by the list: an incoming credit belongs to the candidate at To,
    // an outgoing credit to the candidate at From.
    private record Candidate(int Identity, int[] Incoming, int[] Outgoing);

    internal static string Write(PathAssessmentResult result) => Write(Summarize(result));

    internal static string Write(AssessmentSummary summary) =>
        JsonSerializer.Serialize(Encode(summary));

    internal static AssessmentSummary Summarize(PathAssessmentResult result) =>
        new(
            result.PathKind,
            result.Status,
            [
                .. result.Hops.Select(hop => new HopSummary(
                    hop.Position,
                    hop.Width,
                    hop.Prefix,
                    hop.Outcome,
                    [
                        .. hop.Candidates.Select(candidate => new CandidateSummary(
                            candidate.NodeId,
                            candidate.PublicKey,
                            candidate.Confidence,
                            candidate.Selected,
                            candidate.Reasons,
                            candidate.Supports.IsDefaultOrEmpty
                                ? 0
                                : candidate.Supports.Sum(support => support.Count),
                            candidate.Supports.IsDefault
                                ? ImmutableArray<PathNeighbourSupport>.Empty
                                : candidate.Supports
                        )),
                    ]
                )),
            ]
        );

    // The packet supplies the canonical width and prefix list; hop order is position.
    // Prefixes may be omitted when the assessment has no hops (unsupported kinds and
    // traces); otherwise they must match the stored hop count.
    internal static AssessmentSummary Read(string json, int width, string[]? prefixes)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(json, ReadOptions)
            ?? throw new JsonException("Missing path assessment.");
        if (snapshot.Format != CurrentFormat)
        {
            throw new JsonException("Unknown path assessment format.");
        }
        if (
            snapshot.Keys is null
            || snapshot.Identities is null
            || snapshot.Supports is null
            || snapshot.Hops is null
        )
        {
            throw new JsonException("Missing assessment data.");
        }
        if (!Enum.IsDefined(snapshot.Kind) || !Enum.IsDefined(snapshot.Status))
        {
            throw new JsonException("Invalid assessment.");
        }
        if (
            snapshot.Hops.Length > 0
            && (prefixes is null || prefixes.Length != snapshot.Hops.Length)
        )
        {
            throw new JsonException("Assessment does not match the recorded path.");
        }
        if (prefixes is not null && prefixes.Any(prefix => prefix is null))
        {
            throw new JsonException("Missing hop prefix.");
        }
        foreach (var key in snapshot.Keys)
        {
            if (key is null)
            {
                throw new JsonException("Missing key.");
            }
        }
        foreach (var support in snapshot.Supports)
        {
            if (
                support is null
                || (uint)support.From >= (uint)snapshot.Keys.Length
                || (uint)support.To >= (uint)snapshot.Keys.Length
                || !Enum.IsDefined(support.Basis)
                || support.Count <= 0
            )
            {
                throw new JsonException("Invalid support.");
            }
        }

        var hops = ImmutableArray.CreateBuilder<HopSummary>(snapshot.Hops.Length);
        for (var position = 0; position < snapshot.Hops.Length; position++)
        {
            var hop = snapshot.Hops[position] ?? throw new JsonException("Missing hop.");
            if (hop.Candidates is null || !Enum.IsDefined(hop.Outcome))
            {
                throw new JsonException("Invalid hop.");
            }
            var candidates = ImmutableArray.CreateBuilder<CandidateSummary>(hop.Candidates.Length);
            foreach (var occurrence in hop.Candidates)
            {
                if (
                    occurrence is null
                    || (uint)occurrence.Identity >= (uint)snapshot.Identities.Length
                )
                {
                    throw new JsonException("Unknown candidate identity.");
                }
                var identity = snapshot.Identities[occurrence.Identity];
                if (identity is null || (uint)identity.Key >= (uint)snapshot.Keys.Length)
                {
                    throw new JsonException("Invalid candidate identity.");
                }
                var credits = ImmutableArray.CreateBuilder<PathNeighbourSupport>();
                AddCredits(
                    occurrence.Incoming,
                    identity.Key,
                    PathNeighbourSupportSide.Incoming,
                    snapshot,
                    credits
                );
                AddCredits(
                    occurrence.Outgoing,
                    identity.Key,
                    PathNeighbourSupportSide.Outgoing,
                    snapshot,
                    credits
                );
                var reasons = ImmutableArray.CreateBuilder<PathCandidateReason>();
                reasons.Add(PathCandidateReason.PrefixMatch);
                if (hop.Unique)
                {
                    reasons.Add(PathCandidateReason.UniqueKnownPrefixMatch);
                }
                if (credits.Count > 0)
                {
                    reasons.Add(PathCandidateReason.NeighbourSupport);
                }
                candidates.Add(
                    new CandidateSummary(
                        identity.Id,
                        snapshot.Keys[identity.Key],
                        credits.Count > 0
                            ? PathCandidateConfidence.Strong
                            : PathCandidateConfidence.Weak,
                        false,
                        reasons.ToImmutable(),
                        credits.Sum(credit => credit.Count),
                        credits.ToImmutable()
                    )
                );
            }
            if (hop.Selected is { } selected)
            {
                if (
                    (uint)selected >= (uint)candidates.Count
                    || candidates[selected].Confidence != PathCandidateConfidence.Strong
                )
                {
                    throw new JsonException("Selected candidate is not strong.");
                }
                candidates[selected] = candidates[selected] with { Selected = true };
            }
            hops.Add(
                new HopSummary(
                    position,
                    width,
                    prefixes![position],
                    hop.Outcome,
                    candidates.ToImmutable()
                )
            );
        }
        return new(snapshot.Kind, snapshot.Status, hops.ToImmutable());
    }

    internal static PathAssessmentResult Restore(string json, int width, string[]? prefixes) =>
        ToResult(Read(json, width, prefixes));

    private static void AddCredits(
        int[] references,
        int identityKey,
        PathNeighbourSupportSide side,
        Snapshot snapshot,
        ImmutableArray<PathNeighbourSupport>.Builder credits
    )
    {
        if (references is null)
        {
            throw new JsonException("Missing support references.");
        }
        var seen = new HashSet<int>();
        foreach (var reference in references)
        {
            if ((uint)reference >= (uint)snapshot.Supports.Length || !seen.Add(reference))
            {
                throw new JsonException("Malformed support reference.");
            }
            var support = snapshot.Supports[reference];
            if (
                side == PathNeighbourSupportSide.Incoming
                    ? support.To != identityKey
                    : support.From != identityKey
            )
            {
                throw new JsonException("Support does not belong to this candidate.");
            }
            credits.Add(
                new PathNeighbourSupport(
                    snapshot.Keys[support.From],
                    snapshot.Keys[support.To],
                    support.Basis,
                    side,
                    support.Count
                )
            );
        }
    }

    private static PathAssessmentResult ToResult(AssessmentSummary summary) =>
        new(
            summary.PathKind,
            summary.Status,
            [
                .. summary.Hops.Select(hop => new PathHopAssessment(
                    hop.Position,
                    hop.Width,
                    hop.Prefix,
                    hop.Outcome,
                    [
                        .. hop.Candidates.Select(candidate => new PathCandidateAssessment(
                            candidate.NodeId,
                            candidate.PublicKey,
                            candidate.Confidence,
                            candidate.Selected,
                            candidate.Reasons,
                            candidate.Supports.IsDefault
                                ? ImmutableArray<PathNeighbourSupport>.Empty
                                : candidate.Supports
                        )),
                    ]
                )),
            ]
        );

    private static Snapshot Encode(AssessmentSummary summary)
    {
        var keys = new List<string>();
        var keyIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var identities = new List<Identity>();
        var identityIndexes = new Dictionary<(Guid Id, string Key), int>();
        var supports = new List<Support>();
        var supportIndexes =
            new Dictionary<(int From, int To, PathNeighbourSupportBasis Basis, int Count), int>();
        var hops = new Hop[summary.Hops.Length];

        int Key(string value)
        {
            if (!keyIndexes.TryGetValue(value, out var index))
            {
                index = keys.Count;
                keys.Add(value);
                keyIndexes[value] = index;
            }
            return index;
        }

        for (var position = 0; position < hops.Length; position++)
        {
            var hop = summary.Hops[position];
            if (hop.Position != position)
            {
                throw new InvalidOperationException("Hops must be stored in path order.");
            }
            var unique = hop.Candidates.Any(candidate =>
                !candidate.Reasons.IsDefault
                && candidate.Reasons.Contains(PathCandidateReason.UniqueKnownPrefixMatch)
            );
            int? selected = null;
            var candidates = new Candidate[hop.Candidates.Length];
            for (var index = 0; index < candidates.Length; index++)
            {
                var candidate = hop.Candidates[index];
                if (candidate.Selected)
                {
                    if (selected is not null)
                    {
                        throw new InvalidOperationException(
                            "A hop has more than one selected candidate."
                        );
                    }
                    selected = index;
                }
                var identity = (candidate.NodeId, candidate.PublicKey);
                if (!identityIndexes.TryGetValue(identity, out var identityIndex))
                {
                    identityIndex = identities.Count;
                    identities.Add(new Identity(identity.NodeId, Key(identity.PublicKey)));
                    identityIndexes[identity] = identityIndex;
                }
                var incoming = new List<int>();
                var outgoing = new List<int>();
                foreach (var support in candidate.Supports)
                {
                    var credit = (
                        Key(support.FromKey),
                        Key(support.ToKey),
                        support.Basis,
                        support.Count
                    );
                    if (!supportIndexes.TryGetValue(credit, out var creditIndex))
                    {
                        creditIndex = supports.Count;
                        supports.Add(
                            new Support(credit.Item1, credit.Item2, credit.Item3, credit.Item4)
                        );
                        supportIndexes[credit] = creditIndex;
                    }
                    var references =
                        support.Side == PathNeighbourSupportSide.Incoming ? incoming : outgoing;
                    references.Add(creditIndex);
                }
                candidates[index] = new Candidate(identityIndex, [.. incoming], [.. outgoing]);
            }
            hops[position] = new Hop(hop.Outcome, unique, selected, candidates);
        }

        return new(
            CurrentFormat,
            summary.PathKind,
            summary.Status,
            [.. keys],
            [.. identities],
            [.. supports],
            hops
        );
    }
}
