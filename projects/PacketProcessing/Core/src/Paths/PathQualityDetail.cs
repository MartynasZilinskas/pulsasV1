using System.Collections.Immutable;
using System.Text.Json;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathEvidenceManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Detail is valid only while the source evidence that produced it is retained.
// It carries regions, prefixes and candidate identities, so pruning clears it.
internal static class PathQualityDetail
{
    internal const int FormatVersion = 1;
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    // The stored form and the readable form are the same versioned payload, so a
    // missing, unversioned or reshaped value is rejected and read from evidence.
    internal record Detail
    {
        public required int Version { get; init; }
        public required int MinimumHopPrefixBytes { get; init; }
        public required ImmutableArray<RegionDetail> Regions { get; init; }

        internal bool Valid(int minimum) =>
            Version == FormatVersion
            && MinimumHopPrefixBytes == minimum
            && !Regions.IsDefault
            && Regions.All(region => region is not null && region.Valid);
    }

    internal record RegionDetail
    {
        public required string Code { get; init; }
        public required ImmutableArray<WidthQuality> Widths { get; init; }
        public required ImmutableArray<AmbiguousDetail> Ambiguous { get; init; }

        // Earlier summaries have outcome totals but no missing-prefix breakdown.
        public ImmutableArray<MissingDetail> Missing { get; init; } = [];

        internal bool Valid =>
            Code is { Length: > 0 }
            && !Widths.IsDefault
            && !Ambiguous.IsDefault
            && !Missing.IsDefault
            && Missing.All(item => item is { Prefix.Length: > 0, Count: > 0 })
            && Widths.All(width =>
                width
                    is {
                        Width: > 0,
                        Resolved: >= 0,
                        Ambiguous: >= 0,
                        Unresolved: >= 0,
                        Unknown: >= 0,
                        Pending: >= 0,
                        Excluded: >= 0,
                        Unsupported: >= 0,
                        Rejected: >= 0
                    }
            )
            && Ambiguous.All(item => item is not null && item.Valid);
    }

    internal record MissingDetail(string Prefix, long Count);

    internal record AmbiguousDetail
    {
        public required string Prefix { get; init; }
        public required long Count { get; init; }
        public required ImmutableArray<Guid> CandidateIds { get; init; }

        internal bool Valid => Prefix is { Length: > 0 } && Count >= 0 && !CandidateIds.IsDefault;
    }

    internal static bool TryRead(string? json, int minimum, out Detail detail)
    {
        detail = null!;
        if (json is null)
        {
            return false;
        }
        try
        {
            var stored = JsonSerializer.Deserialize<Detail>(json, ReadOptions);
            if (stored is null || !stored.Valid(minimum))
            {
                return false;
            }
            detail = stored;
            return true;
        }
        catch (Exception error)
            when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    internal class Builder
    {
        private readonly SortedSet<string> regions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Code, int Width), PathEvidenceManager.Counts> widths =
        [];
        private readonly Dictionary<(string Code, string Prefix), Ambiguity> ambiguous = [];
        private readonly Dictionary<(string Code, string Prefix), long> missing = [];

        internal void Missing(string code, string prefix)
        {
            var key = (code, prefix.ToLowerInvariant());
            missing[key] = missing.GetValueOrDefault(key) + 1;
        }

        internal void AddRegion(string code) => regions.Add(code);

        internal PathEvidenceManager.Counts Quality(string code, int width)
        {
            if (!widths.TryGetValue((code, width), out var counts))
            {
                widths[(code, width)] = counts = new();
            }
            return counts;
        }

        internal void Ambiguous(string code, HopSummary hop)
        {
            var prefix = hop.Prefix.ToLowerInvariant();
            if (!ambiguous.TryGetValue((code, prefix), out var affected))
            {
                ambiguous[(code, prefix)] = affected = new();
            }
            affected.Count++;
            affected.Candidates.UnionWith(hop.Candidates.Select(candidate => candidate.NodeId));
        }

        internal SortedDictionary<int, PathEvidenceManager.Counts> Totals()
        {
            var totals = new SortedDictionary<int, PathEvidenceManager.Counts>();
            foreach (var ((_, width), counts) in widths)
            {
                if (!totals.TryGetValue(width, out var total))
                {
                    totals[width] = total = new();
                }
                total.Merge(counts);
            }
            return totals;
        }

        internal string Serialize(int minimum) =>
            JsonSerializer.Serialize(
                new Detail
                {
                    Version = FormatVersion,
                    MinimumHopPrefixBytes = minimum,
                    Regions =
                    [
                        .. regions.Select(code => new RegionDetail
                        {
                            Code = code,
                            Widths =
                            [
                                .. widths
                                    .Where(row => row.Key.Code == code)
                                    .OrderBy(row => row.Key.Width)
                                    .Select(row => row.Value.Build(row.Key.Width)),
                            ],
                            Missing =
                            [
                                .. missing
                                    .Where(row => row.Key.Code == code)
                                    .OrderBy(row => row.Key.Prefix, StringComparer.Ordinal)
                                    .Select(row => new MissingDetail(row.Key.Prefix, row.Value)),
                            ],
                            Ambiguous =
                            [
                                .. ambiguous
                                    .Where(row => row.Key.Code == code)
                                    .OrderBy(row => row.Key.Prefix, StringComparer.Ordinal)
                                    .Select(row => new AmbiguousDetail
                                    {
                                        Prefix = row.Key.Prefix,
                                        Count = row.Value.Count,
                                        CandidateIds = [.. row.Value.Candidates.Order()],
                                    }),
                            ],
                        }),
                    ],
                }
            );

        private class Ambiguity
        {
            public long Count { get; set; }
            public HashSet<Guid> Candidates { get; } = [];
        }
    }
}
