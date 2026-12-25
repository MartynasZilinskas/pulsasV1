using Funcky.Monads;
using NodaTime;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.PacketProcessing.Contracts.Nodes;

public interface IIdentityDeletionManager
{
    record Request(string Key, bool Block, Option<string> Confirmation);

    record Candidate(Guid NodeId, NodeRole Role, long AdvertAt);

    record Refused(string Reason);

    record Report(
        string Key,
        Guid? Node,
        Guid? Observer,
        bool WasExcluded,
        bool RetainBlock,
        int Receptions,
        int Packets,
        int Contents,
        int Measurements,
        int Reporters,
        int Links,
        int Snapshots,
        int Findings,
        int QueueCopies,
        int IdentifiedHours,
        int PrunedHours,
        string Preview,
        string? Blocker,
        bool Applied
    );

    record Expiry(int Removed, int Deferred);

    Task<Either<Refused, Report>> DeleteAsync(Request request, CancellationToken cancellationToken);
    Task<Expiry> ExpireAsync(Instant now, CancellationToken cancellationToken);
}
