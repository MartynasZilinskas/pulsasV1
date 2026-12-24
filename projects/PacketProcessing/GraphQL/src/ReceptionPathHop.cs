using HotChocolate.CostAnalysis.Types;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public class ReceptionPathHop(HopSummary hop)
{
    private const int MaximumPageSize = 20;
    private const int DefaultPageSize = 8;

    public int Position => hop.Position;
    public int Width => hop.Width;
    public string Prefix => hop.Prefix;
    public PathHopOutcome Outcome => hop.Outcome;

    public ReceptionPathCandidate? SelectedCandidate =>
        hop.Candidates.FirstOrDefault(candidate => candidate.Selected) is { } selected
            ? ReceptionPathCandidate.From(selected)
            : null;

    [GraphQLDescription(
        "Display default for the hop, not a resolution: prefers strong candidates, then higher support, then public key order."
    )]
    public ReceptionPathCandidate? PreferredCandidate =>
        hop
            .Candidates.OrderByDescending(candidate =>
                candidate.Confidence == PathCandidateConfidence.Strong
            )
            .ThenByDescending(candidate => candidate.SupportCount)
            .ThenBy(candidate => candidate.PublicKey, StringComparer.Ordinal)
            .FirstOrDefault()
            is { } preferred
            ? ReceptionPathCandidate.From(preferred)
            : null;

    [ListSize(
        AssumedSize = MaximumPageSize,
        SlicingArguments = ["first"],
        SlicingArgumentDefaultValue = DefaultPageSize,
        SizedFields = ["items"],
        RequireOneSlicingArgument = false
    )]
    public ReceptionPathCandidatePage GetCandidates(int first = DefaultPageSize, int offset = 0)
    {
        if (first is < 1 or > MaximumPageSize || offset < 0)
        {
            throw Error(
                "INVALID_INPUT",
                $"Expected first between 1 and {MaximumPageSize}, and a nonnegative offset."
            );
        }

        return new(
            [.. hop.Candidates.Skip(offset).Take(first).Select(ReceptionPathCandidate.From)],
            hop.Candidates.Length,
            hop.Candidates.Length - offset > first
        );
    }
}
