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
        PathAssessmentResult Result
    );
}
