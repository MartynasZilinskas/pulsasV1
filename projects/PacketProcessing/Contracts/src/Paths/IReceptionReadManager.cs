using System.Collections.Immutable;
using System.Text.Json;
using Funcky.Monads;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IReceptionReadManager
{
    Task<ImmutableArray<ReadReceptionResult>> ReadReceptionsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    );

    Task<Dictionary<Guid, ReadPathAssessmentOutcome>> ReadPathAssessmentsAsync(
        IReadOnlyList<Guid> receptionIds,
        CancellationToken cancellationToken
    );

    public record ReadPathAssessmentOutcome(
        Either<ReadPathAssessmentError, ReadPathAssessmentResult> Result
    );

    union ReadPathAssessmentError(
        ReadPathAssessmentError.SnapshotTooLarge,
        ReadPathAssessmentError.InvalidSnapshot
    )
    {
        public record SnapshotTooLarge;

        public record InvalidSnapshot(JsonException Cause);
    }

    public record ReadReceptionResult(
        Guid Id,
        Instant ArrivedAt,
        Instant? HeardAt,
        int? Rssi,
        double? Snr,
        Guid? PacketId,
        ReceptionReadDetails? Details = null
    );

    public record ReadPathAssessmentResult(
        Instant AssessedAt,
        string PolicyVersion,
        AssessmentSummary Result
    );

    public record AssessmentSummary(
        PathAssessmentKind PathKind,
        PathAssessmentStatus Status,
        ImmutableArray<HopSummary> Hops
    );

    public record HopSummary(
        int Position,
        int Width,
        string Prefix,
        PathHopOutcome Outcome,
        ImmutableArray<CandidateSummary> Candidates
    );

    public record CandidateSummary(
        Guid NodeId,
        string PublicKey,
        PathCandidateConfidence Confidence,
        bool Selected,
        ImmutableArray<PathCandidateReason> Reasons,
        int SupportCount,
        ImmutableArray<PathNeighbourSupport> Supports = default
    );
}
