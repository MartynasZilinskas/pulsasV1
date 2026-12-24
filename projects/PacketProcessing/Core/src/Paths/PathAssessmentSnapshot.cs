using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Storage format, independent of the assessment policy. Small and historical
// snapshots are plain PathAssessmentResult JSON. Large ones share edge details
// and concatenate fixed-size provenance records in hop/candidate/support order.
internal static class PathAssessmentSnapshot
{
    private const int CompactFormat = 1;
    private const int RecordBytes = 4 * 16 + 4;
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    private record Edge(
        string FromKey,
        string ToKey,
        PathNeighbourSupportBasis Basis,
        PathNeighbourSupportSide Side
    );

    private record Compact(int Format, AssessmentSummary Summary, Edge[] Edges, byte[] Evidence);

    internal static string Write(PathAssessmentResult result)
    {
        var candidates = result.Hops.SelectMany(hop => hop.Candidates);
        var count = candidates.Sum(c => c.Supports.Length);
        if (count < 64)
        {
            return JsonSerializer.Serialize(result);
        }

        var edges = new Dictionary<Edge, int>();
        var evidence = new byte[checked(count * RecordBytes)];
        var offset = 0;
        foreach (var candidate in candidates)
        {
            foreach (var support in candidate.Supports)
            {
                var edge = new Edge(support.FromKey, support.ToKey, support.Basis, support.Side);
                if (!edges.TryGetValue(edge, out var index))
                {
                    index = edges.Count;
                    edges.Add(edge, index);
                }
                var record = evidence.AsSpan(offset, RecordBytes);
                support.ObservationId.TryWriteBytes(record);
                support.SourcePacketId.TryWriteBytes(record[16..]);
                support.SourceReceptionId.TryWriteBytes(record[32..]);
                support.SourceContentId.TryWriteBytes(record[48..]);
                BinaryPrimitives.WriteInt32LittleEndian(record[64..], index);
                offset += RecordBytes;
            }
        }
        return JsonSerializer.Serialize(
            new Compact(
                CompactFormat,
                Summarize(result),
                [.. edges.OrderBy(e => e.Value).Select(e => e.Key)],
                evidence
            )
        );
    }

    internal static AssessmentSummary Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return IsCompact(root) ? ReadCompact(root).Summary : Summarize(ReadLegacy(root));
    }

    private static bool IsCompact(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected a path assessment object.");
        }
        if (!root.TryGetProperty("Format", out var format))
        {
            return false;
        }
        if (
            format.ValueKind != JsonValueKind.Number
            || !format.TryGetInt32(out var version)
            || version != CompactFormat
        )
        {
            throw new JsonException("Unknown path assessment format.");
        }
        return true;
    }

    private static PathAssessmentResult ReadLegacy(JsonElement root)
    {
        var result = root.Deserialize<PathAssessmentResult>(ReadOptions)
            ?? throw new JsonException("Missing assessment.");
        if (result.Hops.Any(h => h is null || h.Candidates.Any(c => c is null)))
        {
            throw new JsonException("Missing hop or candidate.");
        }
        return result;
    }

    private static Compact ReadCompact(JsonElement root)
    {
        var snapshot = root.Deserialize<Compact>(ReadOptions)
            ?? throw new JsonException("Missing assessment.");
        if (
            snapshot.Edges.Any(e =>
                e is null || !Enum.IsDefined(e.Basis) || !Enum.IsDefined(e.Side)
            )
        )
        {
            throw new JsonException("Invalid support edge.");
        }
        var offset = 0;
        foreach (var hop in snapshot.Summary.Hops)
        {
            if (hop is null)
            {
                throw new JsonException("Missing hop.");
            }
            foreach (var candidate in hop.Candidates)
            {
                if (
                    candidate is null
                    || candidate.SupportCount < 0
                    || candidate.SupportCount > (snapshot.Evidence.Length - offset) / RecordBytes
                )
                {
                    throw new JsonException("Invalid candidate.");
                }
                for (var i = 0; i < candidate.SupportCount; i++, offset += RecordBytes)
                {
                    var index = BinaryPrimitives.ReadInt32LittleEndian(
                        snapshot.Evidence.AsSpan(offset + 64)
                    );
                    if ((uint)index >= snapshot.Edges.Length)
                    {
                        throw new JsonException("Unknown support edge.");
                    }
                    var edge = snapshot.Edges[index];
                    var key =
                        edge.Side == PathNeighbourSupportSide.Incoming ? edge.ToKey : edge.FromKey;
                    if (key != candidate.PublicKey)
                    {
                        throw new JsonException("Support does not belong to this candidate.");
                    }
                }
            }
        }
        if (offset != snapshot.Evidence.Length)
        {
            throw new JsonException("Invalid support evidence.");
        }
        return snapshot;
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
                            c.Supports.Length
                        )),
                    ]
                )),
            ]
        );

    // Archive access only. The Gateway never materializes individual compact supports.
    internal static PathAssessmentResult Restore(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!IsCompact(root))
        {
            return ReadLegacy(root);
        }
        var snapshot = ReadCompact(root);
        var offset = 0;
        ImmutableArray<PathNeighbourSupport> Supports(int count)
        {
            var supports = ImmutableArray.CreateBuilder<PathNeighbourSupport>(count);
            for (var i = 0; i < count; i++)
            {
                var record = snapshot.Evidence.AsSpan(offset, RecordBytes);
                var edge = snapshot.Edges[BinaryPrimitives.ReadInt32LittleEndian(record[64..])];
                supports.Add(
                    new(
                        new Guid(record[..16]),
                        new Guid(record[16..32]),
                        new Guid(record[32..48]),
                        new Guid(record[48..64]),
                        edge.FromKey,
                        edge.ToKey,
                        edge.Basis,
                        edge.Side
                    )
                );
                offset += RecordBytes;
            }
            return supports.MoveToImmutable();
        }
        var summary = snapshot.Summary;
        return new(
            summary.PathKind,
            summary.Status,
            [
                .. summary.Hops.Select(hop => new PathHopAssessment(
                    hop.Position,
                    hop.Width,
                    hop.Prefix,
                    hop.Outcome,
                    [
                        .. hop.Candidates.Select(c => new PathCandidateAssessment(
                            c.NodeId,
                            c.PublicKey,
                            c.Confidence,
                            c.Selected,
                            c.Reasons,
                            Supports(c.SupportCount)
                        )),
                    ]
                )),
            ]
        );
    }
}
