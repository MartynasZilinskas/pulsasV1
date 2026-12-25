using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Observers;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private const string ObserverTotals = "{\"Receptions\":5,\"NonAdvertPayloads\":1}";

    // The recent day and the seven prior days used for link evidence. A sparse
    // baseline keeps the full window boundary and supplies only its last hours, so
    // the missing earlier hours stay unknown instead of looking observed.
    private record HourlyEvidenceWindow(
        Instant End,
        Instant RecentFrom,
        Instant BaselineFrom,
        Instant[] RecentStarts,
        Instant[] BaselineStarts
    );

    private static HourlyEvidenceWindow HourlyWindow(Instant now, int baselineHours = 168)
    {
        var end = HistoryRetention.Hour(now);
        var recentFrom = end - Duration.FromHours(24);
        var baselineFrom = recentFrom - Duration.FromHours(168);
        return new(
            end,
            recentFrom,
            baselineFrom,
            [.. Enumerable.Range(0, 24).Select(hour => recentFrom + Duration.FromHours(hour))],
            [
                .. Enumerable
                    .Range(0, baselineHours)
                    .Select(hour => recentFrom - Duration.FromHours(baselineHours - hour)),
            ]
        );
    }

    private static byte[] PublicKey(byte first, byte second) =>
        [first, second, .. Guid.NewGuid().ToByteArray(), .. Guid.NewGuid().ToByteArray()[..14]];

    private static StoredObserver Observer(Guid id, byte[] publicKey, Instant now) =>
        new()
        {
            Id = id,
            PublicKey = publicKey,
            StatusIntervalSeconds = 60,
            LastStatusArrival = now - Duration.FromSeconds(30),
            LastStatusAt = now - Duration.FromSeconds(30),
            OnlineSince = now - Duration.FromHours(1),
        };

    private static ObserverTrafficHour ObserverHour(Instant start, Guid observerId) =>
        new()
        {
            Start = start,
            ObserverId = observerId,
            Totals = ObserverTotals,
        };

    private static RelayTrafficHour RelayHour(Instant start, Guid nodeId) =>
        new()
        {
            Start = start,
            NodeId = nodeId,
            NonAdvertPayloads = 5,
        };

    private static TrafficHour CompletedTrafficHour(
        Instant start,
        int minimumHopPrefixBytes,
        bool loopsCompleted = false
    )
    {
        var completed = start + Duration.FromHours(1);
        return new()
        {
            Start = start,
            CompletedAt = completed,
            LinksCompletedAt = completed,
            LoopsCompletedAt = loopsCompleted ? completed : null,
            MinimumHopPrefixBytes = minimumHopPrefixBytes,
            Totals = "{}",
        };
    }

    private static LinkTrafficHour LinkHour(
        Instant start,
        LinkEvidenceKind evidence,
        Guid fromNodeId,
        Guid toNodeId,
        byte[]? firstHopPrefix = null
    ) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            Start = start,
            FromNodeId = fromNodeId,
            ToNodeId = evidence == LinkEvidenceKind.ConsecutiveHops ? toNodeId : null,
            Evidence = evidence,
            FirstHopPrefix = evidence == LinkEvidenceKind.AdvertFirstHop ? firstHopPrefix : null,
            FirstAt = start + Duration.FromMinutes(10),
            LastAt = start + Duration.FromMinutes(20),
            Receptions = 5,
        };

    private static LinkTrafficHour DirectAdvertHour(Instant start, Guid fromNodeId, Guid listenerId)
    {
        var first = start + Duration.FromMinutes(5);
        return new()
        {
            Id = Guid.CreateVersion7(),
            Start = start,
            FromNodeId = fromNodeId,
            Evidence = LinkEvidenceKind.DirectAdvert,
            ListenerId = listenerId,
            FirstAt = first,
            LastAt = first + Duration.FromMinutes(1),
            Receptions = 2,
        };
    }

    private static void AddLinkHours(
        TrackingDbContext db,
        Instant[] starts,
        LinkEvidenceKind evidence,
        Guid fromNodeId,
        Guid toNodeId,
        byte[]? firstHopPrefix = null
    )
    {
        foreach (var start in starts)
        {
            db.LinkTrafficHours.Add(
                LinkHour(start, evidence, fromNodeId, toNodeId, firstHopPrefix)
            );
        }
    }

    private static void AddDirectAdvertHours(
        TrackingDbContext db,
        Guid fromNodeId,
        Guid listenerId,
        Instant[] starts
    )
    {
        foreach (var start in starts)
        {
            db.LinkTrafficHours.Add(DirectAdvertHour(start, fromNodeId, listenerId));
        }
    }
}
