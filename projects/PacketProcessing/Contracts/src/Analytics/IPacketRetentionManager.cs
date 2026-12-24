using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface IPacketRetentionManager
{
    record Run(Instant Now);

    record Result(long ReceptionsRemoved, long Backlog);

    Task<Result> CleanAsync(Run run, CancellationToken cancellationToken);
}
