using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface IObserverReportManager
{
    // IngestionFailed describes the single configured MQTT consumer. ReceivingRegions
    // names the configured regions it serves, so a shared failure can be attributed.
    // IngestionFailedSince, when known, keeps an older unrelated gap out of that
    // attribution.
    record Check(
        Instant Now,
        bool IngestionFailed,
        ImmutableArray<string> ReceivingRegions = default,
        Instant? IngestionFailedSince = null
    );

    Task CheckAsync(Check input, CancellationToken cancellationToken);
}
