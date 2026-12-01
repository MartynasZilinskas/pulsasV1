using Funcky;
using Funcky.Monads;

namespace Pulsas.PacketProcessing.Contracts.Chat;

public interface IGroupTextManager
{
    record ProcessGroupTextInput(Guid ReceptionId);

    enum ProcessGroupTextError
    {
        ReceptionPacketNotFound,
        MissingChannel,
        ConcurrentCreation,
    }

    // Caller owns rollback on Left and commits projection together with queue completion.
    Task<Either<ProcessGroupTextError, Unit>> ProcessGroupTextAsync(
        ProcessGroupTextInput input,
        CancellationToken cancellationToken
    );
}
