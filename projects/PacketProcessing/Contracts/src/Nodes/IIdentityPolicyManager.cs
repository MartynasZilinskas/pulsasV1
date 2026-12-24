using Funcky.Monads;

namespace Pulsas.PacketProcessing.Contracts.Nodes;

public interface IIdentityPolicyManager
{
    enum Operation
    {
        Exclude,
        Include,
        Block,
        Unblock,
        RemoveSample,
        InvalidateHop,
        Recalculate,
    }

    record Request(
        Operation Action,
        string PublicKey,
        Guid? Evidence = null,
        short? Position = null
    );

    record Rejected(string Reason);

    record Report(
        string Key,
        Guid? Node,
        Guid? Observer,
        bool Excluded,
        bool Blocked,
        long Reports,
        long Adverts,
        long HopCredits,
        long Samples,
        int Hours,
        int PrunedHours,
        string Effect,
        int Rebuilt,
        int Pending
    );

    Task<Either<Rejected, Report>> RunAsync(
        Request request,
        Option<string> confirmation,
        CancellationToken cancellationToken
    );
}
