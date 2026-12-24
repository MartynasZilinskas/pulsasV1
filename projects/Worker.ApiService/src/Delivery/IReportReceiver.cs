using System.Collections.Immutable;
using Funcky;

namespace Pulsas.Worker.ApiService.Delivery;

public interface IReportReceiver
{
    record ReceiveReportInput(
        Guid ReceptionId,
        ImmutableArray<byte> OriginalReport,
        string Topic,
        string BrokerEndpoint,
        DateTimeOffset ArrivedAt
    );

    // Success means durably queued or deliberately discarded under a full-key block.
    Task<Unit> ReceiveReportAsync(ReceiveReportInput input, CancellationToken cancellationToken);
}
