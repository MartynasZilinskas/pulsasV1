using System.Collections.Immutable;
using Funcky.Monads;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IResolvedHopManager
{
    record Hop(
        Guid NodeId,
        Guid ReceptionId,
        int Position,
        int Width,
        Guid PacketId,
        Guid ContentId
    );

    record Cursor(Guid ReceptionId, int Position);

    record ByRepeater(Guid NodeId, int Limit, Option<Cursor> After = default);

    record ByReception(Guid ReceptionId);

    record ReceptionHops(bool Projected, ImmutableArray<Hop> Hops);

    Task<ImmutableArray<Hop>> ReadRepeaterAsync(
        ByRepeater input,
        CancellationToken cancellationToken
    );

    // None: no saved assessment. A completed projection may legitimately be empty.
    Task<Option<ReceptionHops>> ReadReceptionAsync(
        ByReception input,
        CancellationToken cancellationToken
    );
}
