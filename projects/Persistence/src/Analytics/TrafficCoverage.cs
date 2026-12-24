using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.Persistence.Receptions;

namespace Pulsas.Persistence.Analytics;

public static class TrafficCoverage
{
    public static Task<int> InvalidateAsync(
        IQueryable<MeshPacketReception> affected,
        CancellationToken cancellationToken
    ) =>
        affected.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.TrafficCompacted, false),
            cancellationToken
        );

    // A replacement may have committed against a snapshot predating a late reception.
    // The hour row alone is never permission to prune its source evidence.
    public static IQueryable<TrafficHour> Complete(TrackingDbContext db)
    {
        var width = Duration.FromHours(1);
        return db.TrafficHours.Where(h =>
            !db.MeshPacketReceptions.Any(r =>
                r.ArrivedAt >= h.Start && r.ArrivedAt < h.Start + width && !r.TrafficCompacted
            )
        );
    }
}
