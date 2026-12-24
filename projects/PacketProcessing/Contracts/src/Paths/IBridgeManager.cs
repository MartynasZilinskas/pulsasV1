using Funcky.Monads;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IBridgeManager
{
    enum Window
    {
        Day,
        Week,
        Month,
    }

    record Selection(Guid NodeId, Window Period);

    record Impact(double Score, long LostPairs, long DetourPairs);

    record Report(
        Instant From,
        Instant To,
        Instant CalculatedAt,
        int NodeCount,
        int EdgeCount,
        Option<Impact> Result
    );

    Task<Option<Report>> ReadAsync(Selection selection, CancellationToken cancellationToken);
}
