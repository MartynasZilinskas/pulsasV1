using System.Collections.Immutable;
using Funcky.Monads;
using Pulsas.PacketProcessing.Contracts.Reports;

namespace Pulsas.PacketProcessing.Contracts.Ingestion;

public interface IObserverStatusManager
{
    record StatusInput(ImmutableArray<byte> Payload, ReportContext Context);

    enum StatusError
    {
        InvalidStatus,
        UnknownRegion,
        ConcurrentWrite,
    }

    union StatusResult(StatusResult.Ignored, StatusResult.Changed, StatusResult.Suppressed)
    {
        public record Suppressed;

        public record Ignored;

        public record Changed(Guid ObserverId, bool Created);
    }

    Task<Either<StatusError, StatusResult>> RecordStatusAsync(
        StatusInput input,
        CancellationToken cancellationToken
    );
}
