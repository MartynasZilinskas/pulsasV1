using Funcky.Monads;

namespace Pulsas.PacketProcessing.Contracts.Chat;

public interface IGroupTextManager
{
    record ProcessGroupTextInput(Guid ReceptionId);

    record AddedPublicMessage(Guid ChannelId, Guid MessageId);

    enum ProcessGroupTextError
    {
        ReceptionPacketNotFound,
        MissingChannel,
    }

    // Caller owns rollback on Left and commits projection together with queue completion.
    Task<Either<ProcessGroupTextError, Option<AddedPublicMessage>>> ProcessGroupTextAsync(
        ProcessGroupTextInput input,
        CancellationToken cancellationToken
    );
}
