using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Storage format, independent of the assessment policy. New snapshots store only
// the assessment summary: outcomes, candidates, selections and aggregated
// directional support counts. Old compact snapshots (format 1) and plain results
// remain readable and are converted once by DatabaseSetup. Individual supporting
// observations are never retained, so a snapshot does not grow with history.
internal static class PathAssessmentSnapshot
{
    private const int LegacyCompactFormat = 1;
    private const int SummaryFormat = 2;
    private const int LegacyRecordBytes = 4 * 16 + 4;
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private record Snapshot(int Format, AssessmentSummary Summary);

    private record Probe(int? Format = null);

    private record Edge(
        string FromKey,
        string ToKey,
        PathNeighbourSupportBasis Basis,
        PathNeighbourSupportSide Side
    );

    private record LegacyCompact(AssessmentSummary Summary, Edge[] Edges, byte[] Evidence);

    private record LegacyAssessment(
        PathAssessmentKind PathKind,
        PathAssessmentStatus Status,
        LegacyHop[] Hops
    );

    private record LegacyHop(
        int Position,
        int Width,
        string Prefix,
        PathHopOutcome Outcome,
        LegacyCandidate[] Candidates
    );

    private record LegacyCandidate(
        Guid NodeId,
        string PublicKey,
        PathCandidateConfidence Confidence,
        bool Selected,
        PathCandidateReason[] Reasons,
        [property: JsonConverter(typeof(LegacySupportConverter))]
            ImmutableArray<PathNeighbourSupport> Supports
    );

    internal static string Write(PathAssessmentResult result) =>
        JsonSerializer.Serialize(new Snapshot(SummaryFormat, Summarize(result)));

    // Live reads use this. Only converted summaries reach a live read, so it
    // deserializes once and never probes or decodes the old evidence archive.
    internal static AssessmentSummary Read(string json)
    {
        var snapshot = JsonSerializer.Deserialize<Snapshot>(json, ReadOptions)
            ?? throw new JsonException("Missing assessment.");
        if (snapshot.Format != SummaryFormat)
        {
            throw new JsonException("Live path assessment is not a summary.");
        }
        Validate(snapshot.Summary);
        return snapshot.Summary;
    }

    // Administrative revision (identity deletion) needs the original directional
    // anchors even from an unconverted snapshot. This may decode an old archive.
    internal static PathAssessmentResult Restore(string json) => ToResult(ReadCore(json));

    // DatabaseSetup conversion. Returns the summary-only snapshot text.
    internal static string ConvertToSummary(string json) =>
        JsonSerializer.Serialize(new Snapshot(SummaryFormat, ReadCore(json)));

    private static AssessmentSummary ReadCore(string json)
    {
        var probe = JsonSerializer.Deserialize<Probe>(json, ReadOptions);
        if (probe is null)
        {
            throw new JsonException("Missing path assessment.");
        }
        if (probe.Format is null)
        {
            var summary = Summarize(ReadLegacy(json));
            Validate(summary);
            return summary;
        }
        return probe.Format switch
        {
            SummaryFormat => Read(json),
            LegacyCompactFormat => ReadLegacyCompact(json),
            _ => throw new JsonException("Unknown path assessment format."),
        };
    }

    private static AssessmentSummary ReadLegacyCompact(string json)
    {
        var legacy = JsonSerializer.Deserialize<LegacyCompact>(json, ReadOptions)
            ?? throw new JsonException("Missing assessment.");
        if (
            legacy.Summary is null
            || legacy.Summary.Hops.IsDefault
            || legacy.Edges is null
            || legacy.Evidence is null
            || legacy.Edges.Any(edge =>
                edge is null || !Enum.IsDefined(edge.Basis) || !Enum.IsDefined(edge.Side)
            )
        )
        {
            throw new JsonException("Invalid support edge.");
        }
        var evidence = legacy.Evidence;
        var offset = 0;
        var hops = ImmutableArray.CreateBuilder<HopSummary>();
        foreach (var hop in legacy.Summary.Hops)
        {
            if (hop is null)
            {
                throw new JsonException("Missing hop.");
            }
            var candidates = ImmutableArray.CreateBuilder<CandidateSummary>();
            foreach (var candidate in hop.Candidates)
            {
                if (
                    candidate is null
                    || candidate.SupportCount < 0
                    || candidate.SupportCount > (evidence.Length - offset) / LegacyRecordBytes
                )
                {
                    throw new JsonException("Invalid candidate.");
                }
                var supports = new Dictionary<SupportKey, int>();
                for (var i = 0; i < candidate.SupportCount; i++, offset += LegacyRecordBytes)
                {
                    var index = BinaryPrimitives.ReadInt32LittleEndian(
                        evidence.AsSpan(offset + 64)
                    );
                    if ((uint)index >= legacy.Edges.Length)
                    {
                        throw new JsonException("Unknown support edge.");
                    }
                    var edge = legacy.Edges[index];
                    var key =
                        edge.Side == PathNeighbourSupportSide.Incoming ? edge.ToKey : edge.FromKey;
                    if (key != candidate.PublicKey)
                    {
                        throw new JsonException("Support does not belong to this candidate.");
                    }
                    var support = new SupportKey(edge.FromKey, edge.ToKey, edge.Basis, edge.Side);
                    supports[support] = supports.GetValueOrDefault(support) + 1;
                }
                candidates.Add(candidate with { Supports = [.. Aggregate(supports)] });
            }
            hops.Add(hop with { Candidates = candidates.ToImmutable() });
        }
        if (offset != evidence.Length)
        {
            throw new JsonException("Invalid support evidence.");
        }
        var summary = legacy.Summary with { Hops = hops.ToImmutable() };
        Validate(summary);
        return summary;
    }

    private static PathAssessmentResult ReadLegacy(string json)
    {
        var legacy = JsonSerializer.Deserialize<LegacyAssessment>(json, ReadOptions)
            ?? throw new JsonException("Missing assessment.");
        if (legacy.Hops is null || legacy.Hops.Any(h => h is null || h.Candidates is null))
        {
            throw new JsonException("Missing hop or candidate.");
        }
        return new(
            legacy.PathKind,
            legacy.Status,
            [
                .. legacy.Hops.Select(hop => new PathHopAssessment(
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
                            [.. candidate.Reasons ?? []],
                            candidate.Supports.IsDefault
                                ? ImmutableArray<PathNeighbourSupport>.Empty
                                : candidate.Supports
                        )),
                    ]
                )),
            ]
        );
    }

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
                        .. hop.Candidates.Select(c => new CandidateSummary(
                            c.NodeId,
                            c.PublicKey,
                            c.Confidence,
                            c.Selected,
                            c.Reasons,
                            c.Supports.IsDefault ? 0 : c.Supports.Sum(s => s.Count),
                            c.Supports.IsDefault
                                ? ImmutableArray<PathNeighbourSupport>.Empty
                                : c.Supports
                        )),
                    ]
                )),
            ]
        );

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

    private static void Validate(AssessmentSummary summary)
    {
        if (
            summary.Hops.IsDefault
            || !Enum.IsDefined(summary.PathKind)
            || !Enum.IsDefined(summary.Status)
        )
        {
            throw new JsonException("Invalid assessment.");
        }
        foreach (var hop in summary.Hops)
        {
            if (
                hop is null
                || hop.Candidates.IsDefault
                || !Enum.IsDefined(hop.Outcome)
                || hop.Width < 0
                || hop.Prefix is null
            )
            {
                throw new JsonException("Invalid hop.");
            }
            foreach (var candidate in hop.Candidates)
            {
                if (
                    candidate is null
                    || candidate.PublicKey is null
                    || !Enum.IsDefined(candidate.Confidence)
                    || candidate.SupportCount < 0
                    || candidate.Reasons.IsDefault
                    || candidate.Reasons.Any(reason => !Enum.IsDefined(reason))
                )
                {
                    throw new JsonException("Invalid candidate.");
                }
                if (candidate.Supports.IsDefault)
                {
                    if (candidate.SupportCount > 0)
                    {
                        throw new JsonException(
                            "Missing support details for a credited candidate."
                        );
                    }
                    continue;
                }
                var count = 0;
                foreach (var support in candidate.Supports)
                {
                    if (
                        support is null
                        || support.FromKey is null
                        || support.ToKey is null
                        || !Enum.IsDefined(support.Basis)
                        || !Enum.IsDefined(support.Side)
                        || support.Count <= 0
                    )
                    {
                        throw new JsonException("Invalid support.");
                    }
                    if (
                        (
                            support.Side == PathNeighbourSupportSide.Incoming
                            && support.ToKey != candidate.PublicKey
                        )
                        || (
                            support.Side == PathNeighbourSupportSide.Outgoing
                            && support.FromKey != candidate.PublicKey
                        )
                    )
                    {
                        throw new JsonException("Support does not belong to this candidate.");
                    }
                    count += support.Count;
                }
                if (count != candidate.SupportCount)
                {
                    throw new JsonException("Support counts do not match.");
                }
            }
        }
    }

    private readonly record struct SupportKey(
        string FromKey,
        string ToKey,
        PathNeighbourSupportBasis Basis,
        PathNeighbourSupportSide Side
    );

    private static IEnumerable<PathNeighbourSupport> Aggregate(
        Dictionary<SupportKey, int> supports
    ) =>
        supports
            .OrderBy(pair => pair.Key.FromKey, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.ToKey, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Side)
            .ThenBy(pair => pair.Key.Basis)
            .Select(pair => new PathNeighbourSupport(
                pair.Key.FromKey,
                pair.Key.ToKey,
                pair.Key.Basis,
                pair.Key.Side,
                pair.Value
            ));

    // Plain historical snapshots list every supporting observation inline. Count
    // the directional anchors without constructing per-observation objects.
    private sealed class LegacySupportConverter
        : JsonConverter<ImmutableArray<PathNeighbourSupport>>
    {
        public override ImmutableArray<PathNeighbourSupport> Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        )
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw new JsonException("Expected support records.");
            }
            var supports = new Dictionary<SupportKey, int>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new JsonException("Expected a support record.");
                }
                string? from = null;
                string? to = null;
                PathNeighbourSupportBasis? basis = null;
                PathNeighbourSupportSide? side = null;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        throw new JsonException("Expected a support property.");
                    }
                    var name = reader.GetString();
                    if (!reader.Read())
                    {
                        throw new JsonException("Missing support value.");
                    }
                    switch (name)
                    {
                        case "FromKey":
                            from = reader.GetString();
                            break;
                        case "ToKey":
                            to = reader.GetString();
                            break;
                        case "Basis":
                            basis = Parse<PathNeighbourSupportBasis>(reader.GetString());
                            break;
                        case "Side":
                            side = Parse<PathNeighbourSupportSide>(reader.GetString());
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }
                if (from is null || to is null || basis is null || side is null)
                {
                    throw new JsonException("Invalid support record.");
                }
                var key = new SupportKey(from, to, basis.Value, side.Value);
                supports[key] = supports.GetValueOrDefault(key) + 1;
            }
            return [.. Aggregate(supports)];
        }

        private static T Parse<T>(string? value)
            where T : struct, Enum =>
            Enum.TryParse<T>(value, out var parsed) && Enum.IsDefined(parsed)
                ? parsed
                : throw new JsonException("Invalid support value.");

        public override void Write(
            Utf8JsonWriter writer,
            ImmutableArray<PathNeighbourSupport> value,
            JsonSerializerOptions options
        ) => throw new NotSupportedException("Legacy support records are read-only.");
    }
}
