using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Telemetry;

public interface ITelemetryCompactionManager
{
    record Run(Instant Now, bool Cleanup);

    record Target(Guid NodeId, Run Run);

    record Result(int Summaries, int Pruned, int Expired, long Pending);

    Task<ImmutableArray<Guid>> PendingAsync(Run run, CancellationToken cancellationToken);
    Task<Result> MaintainAsync(Target target, CancellationToken cancellationToken);
}
