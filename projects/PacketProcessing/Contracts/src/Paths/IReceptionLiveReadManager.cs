using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IReceptionLiveReadManager
{
    Task<ReadReceptionResult?> ReadMatchingReceptionAsync(
        Guid id,
        ReceptionFilter filter,
        CancellationToken cancellationToken
    );

    Task<ObserverRow?> ReadObserverAsync(Guid id, CancellationToken cancellationToken);
}
