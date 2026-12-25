using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.Persistence.Receptions;

namespace Pulsas.Persistence.Analytics;

public static class TrafficCoverage
{
    // Gateway contexts carry a retained-detail cutoff; maintenance contexts do not.
    // Neither a partial hour nor a late reception can establish link coverage.
    public static IQueryable<Instant> LinkHours(
        TrackingDbContext db,
        Instant from,
        Instant to,
        int minimum
    )
    {
        var width = Duration.FromHours(1);
        if (db.HistoryStart is { } cutoff && cutoff > from)
        {
            from = cutoff;
        }
        return Complete(db)
            .Where(hour =>
                hour.Start >= from
                && hour.Start + width <= to
                && hour.MinimumHopPrefixBytes == minimum
                && hour.LinksCompletedAt != null
                && !db.TrafficPruningHours.Any(pruned => pruned.Start == hour.Start)
            )
            .Select(hour => hour.Start)
            .OrderBy(start => start);
    }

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
