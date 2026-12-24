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

    union IngestReportResult(
        IngestReportResult.Duplicate,
        IngestReportResult.Captured,
        IngestReportResult.Suppressed
    )
    {
        public record Suppressed;

        public record Duplicate(Guid ReceptionId);

        public record Captured(Guid ReceptionId, Option<PacketContentIdentity> Content)
        {
            public Option<LinkedPublicMessage> PublicMessage { get; init; }
            public Guid? PacketNeedingAlias { get; init; }
            public Guid? NewObserverId { get; init; }
        }
    }

    record LinkedPublicMessage(Guid ChannelId, Guid MessageId);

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
