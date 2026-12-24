using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface ITrafficCompactionManager
{
    record Run(Instant Now);

    record Hour(Instant Start, Instant Now);

    enum Outcome
    {
        Completed,
        AwaitingProcessing,
        NoEvidence,
        OutsideRetention,
        Open,
    }

    Task<ImmutableArray<Instant>> PendingAsync(Run run, CancellationToken cancellationToken);
    Task<Outcome> CompactAsync(Hour hour, CancellationToken cancellationToken);
    Task<int> ExpireAsync(Run run, CancellationToken cancellationToken);
}
