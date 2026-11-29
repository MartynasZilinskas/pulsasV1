using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class PathAssessmentLoader
{
    // The Gateway cost budget admits at most two assessment reads per operation.
    // Each batch can transfer at most two snapshots of up to 4 MiB each.
    [DataLoader(MaxBatchSize = 2)]
    public static Task<
        Dictionary<Guid, ReadPathAssessmentOutcome>
    > GetPathAssessmentByReceptionIdAsync(
        IReadOnlyList<Guid> ids,
        IReceptionReadManager reads,
        CancellationToken cancellationToken
    ) => reads.ReadPathAssessmentsAsync(ids, cancellationToken);
}
