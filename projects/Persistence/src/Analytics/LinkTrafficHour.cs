using NodaTime;

namespace Pulsas.Persistence.Analytics;

// Directed neighbour evidence for one UTC hour. It stores no payload identity and
// no per-hearing observer: a direct advert keeps only the listening observer, and
// the receiver is resolved through the current catalogue at read time.
public class LinkTrafficHour
{
    public required Guid Id { get; init; }
    public Instant Start { get; init; }
    public Guid FromNodeId { get; init; }
    public Guid? ToNodeId { get; init; }
    public Guid? ListenerId { get; init; }
    public LinkEvidenceKind Evidence { get; init; }
    public byte[]? FirstHopPrefix { get; init; }
    public Instant FirstAt { get; init; }
    public Instant LastAt { get; init; }
    public long Receptions { get; init; }
    public double SnrSum { get; init; }
    public long SnrCount { get; init; }
    public long RssiSum { get; init; }
    public long RssiCount { get; init; }
}

public enum LinkEvidenceKind
{
    DirectAdvert,
    AdvertFirstHop,
    ConsecutiveHops,
}
