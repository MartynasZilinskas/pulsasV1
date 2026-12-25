using NodaTime;

namespace Pulsas.Persistence.Analytics;

// Only counts and ranges. No keys, names, prefixes, regions or packet identifiers.
public class TrafficHour
{
    public Instant Start { get; init; }
    public Instant CompletedAt { get; init; }
    public int MinimumHopPrefixBytes { get; init; }

    // Marks that directed-link detail was summarised for this hour. Legacy
    // completed hours leave it null until the Worker backfills them.
    public Instant? LinksCompletedAt { get; set; }
    public Instant? LoopsCompletedAt { get; set; }
    public required string Totals { get; init; }
}
