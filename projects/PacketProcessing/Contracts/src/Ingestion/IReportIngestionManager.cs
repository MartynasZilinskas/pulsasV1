using System.Collections.Immutable;
using Funcky.Monads;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.Contracts.Reports;

namespace Pulsas.PacketProcessing.Contracts.Ingestion;

public interface IReportIngestionManager
{
    record IngestReportInput(
        Guid ReceptionId,
        string BrokerEndpoint,
        IPacketProcessingManager.Input Report
    );

    record IngestReportResult(
        Guid ReceptionId,
        bool IsDuplicate,
        Option<PacketContentIdentity> Content
    );

    record PacketContentIdentity(
        PacketType Type,
        short PayloadVersion,
        ImmutableArray<byte> PayloadHash
    );

    union IngestReportError(
        IngestReportError.InvalidReport,
        IngestReportError.UnknownRegion,
        IngestReportError.ConcurrentCreation
    )
    {
        public record InvalidReport(ReportError Cause);

        public record UnknownRegion;

        public record ConcurrentCreation;
    }

    Task<Either<IngestReportError, IngestReportResult>> IngestReportAsync(
        IngestReportInput input,
        CancellationToken cancellationToken
    );
}
