using System.Data;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A long neighbour link can be a useful radio observation even when nothing is
// wrong. The detector compares the last complete day with the preceding week and
// records a direction only when it is unusually long for the local mesh and was
// absent from a known prior history. Missing positions, moderation, ambiguous
// prefixes and incomplete summaries never become observations.
public class DistantLinkManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : IDistantLinkManager
{
    private static readonly Duration RecentWindow = Duration.FromHours(24);
    private static readonly Duration BaselineWindow = Duration.FromHours(168);

    // One batch is one unit of work with one pair of coordination locks, so the
    // network-wide identity lock is never held for the whole link catalogue.
    private const int BatchSize = 256;

    // Three quarters of the prior week must be readable before a missing route is
    // treated as new rather than as insufficient history.
    private const int MinimumBaselineCoveredHours = 126;

    // A complete covered day without the link is required before an observation
    // expires. A gap makes the recent day unknown instead of ending the observation.
    private const int MinimumRecentCoveredHours = 24;

    // Local links shorter than this are ordinary regardless of how quiet the mesh
    // is. The floor can only rise when the readable prior links show a longer norm.
    private const double MinimumDistantKm = 100;
    private const int MinimumLocalSample = 8;

    private const double EarthRadiusKm = 6371.0088;
    private const double LocationMatchDegrees = 1e-6;

    private const string VerifiedAdvertSource = "Verified advert";
    private const string StoredRegistrySource = "Stored registry";

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var recentFrom = end - RecentWindow;
        var baselineFrom = recentFrom - BaselineWindow;
        Guid? after = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Delivery and maintenance create one context per unit of work. A batch is
            // one unit of work and must not share change tracking with either.
            await using var database = await databases.CreateDbContextAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            await IdentityGate.AcquireAsync(database, false, cancellationToken);
            await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
            // Evidence comes from one repeatable snapshot taken after the gates. Hours
            // that change after this point are seen by the next check instead.
            await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
            await using var snapshot = await evidence.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken
            );
            var covered = await CoveredHoursAsync(evidence, baselineFrom, end, cancellationToken);
            var candidates = await CandidatesAsync(
                evidence,
                recentFrom,
                end,
                after,
                cancellationToken
            );
            if (candidates.Length == 0)
            {
                break;
            }
            await EvaluateAsync(
                database,
                evidence,
                candidates,
                now,
                recentFrom,
                end,
                covered,
                cancellationToken
            );
            await database.SaveChangesAsync(cancellationToken);
            await snapshot.CommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            after = candidates[^1];
            if (candidates.Length < BatchSize)
            {
                break;
            }
        }
    }

    // Only hours that were summarised with the active prefix policy can be compared.
    // A pruned hour can never be rebuilt, and an hour with late detail is incomplete,
    // so neither may turn missing detail into a new or expired link.
    private async Task<Instant[]> CoveredHoursAsync(
        TrackingDbContext database,
        Instant from,
        Instant to,
        CancellationToken cancellationToken
    ) =>
        await TrafficCoverage
            .Complete(database)
            .Where(hour =>
                hour.Start >= from
                && hour.Start < to
                && hour.MinimumHopPrefixBytes == hops.MinimumBytes
                && hour.LinksCompletedAt != null
                && !database.TrafficPruningHours.Any(pruned => pruned.Start == hour.Start)
            )
            .Select(hour => hour.Start)
            .OrderBy(start => start)
            .ToArrayAsync(cancellationToken);

    // Keyset paging over the stable source identifiers. Open observations stay in the
    // catalogue even when their prior hours have already been pruned.
    private async Task<Guid[]> CandidatesAsync(
        TrackingDbContext database,
        Instant recentFrom,
        Instant end,
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        var sources = database
            .LinkTrafficHours.AsNoTracking()
            .Where(row => row.Start >= recentFrom && row.Start < end)
            .Select(row => row.FromNodeId)
            .Union(
                database
                    .DistantLinkFindings.Where(finding =>
                        finding.Open == true && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                    )
                    .Select(finding => finding.FromNodeId)
            );
        if (after is { } cursor)
        {
            sources = sources.Where(source => source > cursor);
        }
        return await sources
            .OrderBy(source => source)
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);
    }

    private async Task EvaluateAsync(
        TrackingDbContext database,
        TrackingDbContext evidence,
        Guid[] candidates,
        Instant now,
        Instant recentFrom,
        Instant end,
        Instant[] covered,
        CancellationToken cancellationToken
    )
    {
        var recentStarts = covered.Where(start => start >= recentFrom).ToArray();
        var baselineStarts = covered.Where(start => start < recentFrom).ToArray();
        // Directions are resolved exactly as the path readers resolve the stored
        // summaries, including moderation and ambiguous first-hop prefixes.
        var (restricted, unique) = await PathEvidenceManager.PrefixesAsync(
            evidence,
            hops.MinimumBytes,
            cancellationToken
        );
        var listeners = await PathEvidenceManager.ListenersAsync(evidence, cancellationToken);
        var starts = covered;
        // The matching rows are streamed once and folded into per-direction evidence,
        // so a busy hour never materialises every link-hour at once.
        var rows = evidence
            .LinkTrafficHours.AsNoTracking()
            .Where(row => starts.Contains(row.Start) && candidates.Contains(row.FromNodeId))
            .Select(row => new LinkRow(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                row.Start,
                row.Receptions,
                row.FirstAt,
                row.LastAt
            ))
            .AsAsyncEnumerable()
            .WithCancellation(cancellationToken);
        var baseline = new HashSet<LinkPair>();
        var baselineBySource = new Dictionary<Guid, HashSet<LinkPair>>();
        var recent = new Dictionary<LinkPair, Accumulator>();
        await foreach (var row in rows)
        {
            var direction = PathEvidenceManager.Resolve(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                restricted,
                unique,
                listeners
            );
            if (direction is not { To: { } target } resolved)
            {
                continue;
            }
            // Novelty is a directed pair. Different evidence or prefix widths that
            // resolve to the same receiver are the same neighbour relationship.
            var pair = new LinkPair(resolved.From, target);
            if (row.Start < recentFrom)
            {
                baseline.Add(pair);
                if (!baselineBySource.TryGetValue(pair.From, out var sourcePairs))
                {
                    baselineBySource[pair.From] = sourcePairs = [];
                }
                sourcePairs.Add(pair);
                continue;
            }
            if (!recent.TryGetValue(pair, out var accumulator))
            {
                recent[pair] = accumulator = new();
            }
            accumulator.Include(row.Start, row.Receptions, row.FirstAt, row.LastAt, row.Evidence);
        }
        // An open observation is refreshed even when its direction no longer appears
        // in any covered hour.
        var openRows = await database
            .DistantLinkFindings.Where(finding =>
                finding.Open == true
                && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                && candidates.Contains(finding.FromNodeId)
            )
            .ToArrayAsync(cancellationToken);
        // A pair has one open observation regardless of the evidence that first
        // presented it. The stored evidence remains the presentation.
        var open = openRows.ToDictionary(finding => new LinkPair(
            finding.FromNodeId,
            finding.ToNodeId
        ));
        var pairs = recent.Keys.Concat(open.Keys).Distinct().ToArray();
        var endpointIds = baseline
            .Concat(recent.Keys)
            .SelectMany(pair => new[] { pair.From, pair.To })
            .Distinct()
            .ToArray();
        var positions = await PositionsAsync(evidence, endpointIds, cancellationToken);
        var thresholds = LocalThresholds(baselineBySource, positions);
        var expiring = open.Where(pair => !recent.ContainsKey(pair.Key))
            .Select(pair => pair.Key)
            .ToArray();
        var activity = await ResolvedActivityAsync(
            evidence,
            expiring.SelectMany(pair => new[] { pair.From, pair.To }).Distinct().ToArray(),
            recentStarts,
            restricted,
            unique,
            listeners,
            cancellationToken
        );
        var recentCovered = recentStarts.Length >= MinimumRecentCoveredHours;
        var historyKnown = baselineStarts.Length >= MinimumBaselineCoveredHours;
        foreach (var pair in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accumulator = recent.GetValueOrDefault(pair);
            var finding = open.GetValueOrDefault(pair);
            if (accumulator is not null)
            {
                if (finding is null)
                {
                    // A route that was seen in the readable prior week is familiar,
                    // even when that week is too sparse to prove anything else.
                    if (baseline.Contains(pair))
                    {
                        continue;
                    }
                    if (
                        !positions.TryGetValue(pair.From, out var source)
                        || !positions.TryGetValue(pair.To, out var target)
                    )
                    {
                        continue;
                    }
                    var distance = DistanceKm(
                        source.Latitude,
                        source.Longitude,
                        target.Latitude,
                        target.Longitude
                    );
                    var threshold = thresholds.TryGetValue(pair.From, out var local)
                        ? local
                        : MinimumDistantKm;
                    if (distance < threshold)
                    {
                        continue;
                    }
                    database.DistantLinkFindings.Add(
                        new DistantLinkFinding
                        {
                            Id = GuidV7.Create(clock),
                            FromNodeId = pair.From,
                            ToNodeId = pair.To,
                            Evidence = accumulator.Evidence,
                            Open = true,
                            DetectedAt = now,
                            CheckedAt = now,
                            FirstObserved = accumulator.FirstObserved,
                            LastObserved = accumulator.LastObserved,
                            Receptions = accumulator.Receptions,
                            ActiveHours = accumulator.ActiveHours,
                            PriorCoveredHours = baselineStarts.Length,
                            MinimumHopPrefixBytes = hops.MinimumBytes,
                            DistanceKm = distance,
                            FromLatitude = source.Latitude,
                            FromLongitude = source.Longitude,
                            ToLatitude = target.Latitude,
                            ToLongitude = target.Longitude,
                            ThresholdKm = threshold,
                            FromLocationSource = source.Source,
                            ToLocationSource = target.Source,
                            HistoryUnknown = !historyKnown,
                        }
                    );
                    continue;
                }
                RefreshObserved(finding, now, accumulator);
                continue;
            }
            if (finding is null)
            {
                continue;
            }
            RefreshUnobserved(finding, now);
            // Expiry needs a covered recent day and positive activity at both ends.
            // Silence from an unreadable day or a quiet endpoint is never recovery.
            if (recentCovered && activity.Contains(pair.From) && activity.Contains(pair.To))
            {
                finding.Open = null;
                finding.RecoveredAt = now;
            }
        }
    }

    private static void RefreshObserved(
        DistantLinkFinding finding,
        Instant now,
        Accumulator accumulator
    )
    {
        // FirstObserved is the occurrence's true first observation and is never lost
        // as older hours slide out of the rolling window. Reception count and active
        // hours describe only the current 24-hour window, recomputed from completed
        // summaries so late or backfilled evidence is included.
        finding.CheckedAt = now;
        finding.Open = true;
        finding.FirstObserved = Instant.Min(finding.FirstObserved, accumulator.FirstObserved);
        finding.LastObserved = Instant.Max(finding.LastObserved, accumulator.LastObserved);
        finding.Receptions = accumulator.Receptions;
        finding.ActiveHours = accumulator.ActiveHours;
    }

    private static void RefreshUnobserved(DistantLinkFinding finding, Instant now)
    {
        finding.CheckedAt = now;
    }

    // Expiry activity comes from resolved eligible directions, never from raw endpoint
    // columns. First-hop destinations must resolve uniquely, and moderation or an
    // ambiguous prefix makes a direction ineligible for proving an endpoint active.
    private static async Task<HashSet<Guid>> ResolvedActivityAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        Instant[] recentStarts,
        HashSet<Guid> restricted,
        Dictionary<string, Guid> unique,
        Dictionary<Guid, Guid> listeners,
        CancellationToken cancellationToken
    )
    {
        var active = new HashSet<Guid>();
        if (nodeIds.Length == 0 || recentStarts.Length == 0)
        {
            return active;
        }
        var endpointListeners = listeners
            .Where(pair => nodeIds.Contains(pair.Value))
            .Select(pair => pair.Key)
            .ToArray();
        var endpointPrefixes = unique
            .Where(pair => nodeIds.Contains(pair.Value))
            .Select(pair => Convert.FromHexString(pair.Key))
            .ToArray();
        var rows = database
            .LinkTrafficHours.AsNoTracking()
            .Where(row =>
                recentStarts.Contains(row.Start)
                && (
                    nodeIds.Contains(row.FromNodeId)
                    || (row.ToNodeId != null && nodeIds.Contains(row.ToNodeId.Value))
                    || (row.ListenerId != null && endpointListeners.Contains(row.ListenerId.Value))
                    || (
                        row.Evidence == LinkEvidenceKind.AdvertFirstHop
                        && row.FirstHopPrefix != null
                        && endpointPrefixes.Contains(row.FirstHopPrefix)
                    )
                )
            )
            .Select(row => new LinkRow(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                row.Start,
                row.Receptions,
                row.FirstAt,
                row.LastAt
            ))
            .AsAsyncEnumerable()
            .WithCancellation(cancellationToken);
        await foreach (var row in rows)
        {
            var direction = PathEvidenceManager.Resolve(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                restricted,
                unique,
                listeners
            );
            if (direction is not { } resolved)
            {
                continue;
            }
            if (nodeIds.Contains(resolved.From))
            {
                active.Add(resolved.From);
            }
            if (resolved.To is { } destination && nodeIds.Contains(destination))
            {
                active.Add(destination);
            }
        }
        return active;
    }

    // A position is usable only when it is a real point inside the coordinate
    // range. A missing or sentinel position never produces a distance.
    private static async Task<Dictionary<Guid, PositionedNode>> PositionsAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        CancellationToken cancellationToken
    )
    {
        if (nodeIds.Length == 0)
        {
            return [];
        }
        var nodes = await database
            .MeshNodes.AsNoTracking()
            .Where(node => nodeIds.Contains(node.Id))
            .Select(node => new NodeRow(node.Id, node.Location, node.LatestAdvertPacketId))
            .ToArrayAsync(cancellationToken);
        var packetIds = nodes
            .Where(node => node.LatestAdvertPacketId != null)
            .Select(node => node.LatestAdvertPacketId!.Value)
            .Distinct()
            .ToArray();
        var proofs = new Dictionary<Guid, LocationProof>();
        if (packetIds.Length > 0)
        {
            var rows = await database
                .MeshPackets.AsNoTracking()
                .Where(packet => packetIds.Contains(packet.Id))
                .Select(packet => new
                {
                    packet.Id,
                    packet.Content.PayloadFacts,
                    packet.Content.SignatureVerification.Status,
                })
                .ToArrayAsync(cancellationToken);
            proofs = rows.ToDictionary(
                row => row.Id,
                row => new LocationProof(row.PayloadFacts, row.Status)
            );
        }
        var positions = new Dictionary<Guid, PositionedNode>();
        foreach (var node in nodes)
        {
            if (!Usable(node.Location, out var latitude, out var longitude))
            {
                continue;
            }
            var source =
                node.LatestAdvertPacketId is { } packetId
                && proofs.TryGetValue(packetId, out var proof)
                && ProvenByAdvert(proof, latitude, longitude)
                    ? VerifiedAdvertSource
                    : StoredRegistrySource;
            positions[node.Id] = new(latitude, longitude, source);
        }
        return positions;
    }

    private static bool Usable(Point? location, out double latitude, out double longitude)
    {
        latitude = 0;
        longitude = 0;
        if (location is null || location.IsEmpty)
        {
            return false;
        }
        latitude = location.Y;
        longitude = location.X;
        return double.IsFinite(latitude)
            && double.IsFinite(longitude)
            && latitude is >= -90 and <= 90
            && longitude is >= -180 and <= 180
            && !(latitude == 0 && longitude == 0);
    }

    // Node.SourceType says where the node record came from, not where its current
    // coordinates came from. Only the latest verified advert can prove an advert
    // coordinate; anything else is reported as the stored registry value.
    private static bool ProvenByAdvert(LocationProof proof, double latitude, double longitude) =>
        proof.Status == AdvertSignatureStatus.Verified
        && proof.Facts?.Advert
            is {
                LatitudeMicrodegrees: int latitudeMicrodegrees,
                LongitudeMicrodegrees: int longitudeMicrodegrees,
            }
        && Math.Abs(latitude - latitudeMicrodegrees / 1e6) <= LocationMatchDegrees
        && Math.Abs(longitude - longitudeMicrodegrees / 1e6) <= LocationMatchDegrees;

    // The prior links of one source are the local sample. Sources are never mixed:
    // a sparse page must not borrow a long typical distance from another source.
    private static Dictionary<Guid, double> LocalThresholds(
        Dictionary<Guid, HashSet<LinkPair>> baseline,
        Dictionary<Guid, PositionedNode> positions
    )
    {
        var thresholds = new Dictionary<Guid, double>();
        foreach (var (source, keys) in baseline)
        {
            var distances = keys.GroupBy(key => key.To)
                .Select(group =>
                    TryDistance(positions, group.First(), out var distance) ? distance : double.NaN
                )
                .Where(distance => !double.IsNaN(distance))
                .ToArray();
            thresholds[source] = LocalThreshold(distances);
        }
        return thresholds;
    }

    // The prior links of the same source are the local sample. A short local norm
    // keeps the 100 km floor; a longer norm raises the threshold so an ordinary
    // regional route is not reported as unusual.
    private static double LocalThreshold(double[] distances)
    {
        if (distances.Length < MinimumLocalSample)
        {
            return MinimumDistantKm;
        }
        var sorted = distances.OrderBy(distance => distance).ToArray();
        var middle = sorted.Length / 2;
        var typical =
            sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        return Math.Max(MinimumDistantKm, typical);
    }

    private static bool TryDistance(
        Dictionary<Guid, PositionedNode> positions,
        LinkPair pair,
        out double distance
    )
    {
        distance = 0;
        if (
            !positions.TryGetValue(pair.From, out var source)
            || !positions.TryGetValue(pair.To, out var target)
        )
        {
            return false;
        }
        distance = DistanceKm(source.Latitude, source.Longitude, target.Latitude, target.Longitude);
        return true;
    }

    internal static double DistanceKm(
        double sourceLatitude,
        double sourceLongitude,
        double targetLatitude,
        double targetLongitude
    )
    {
        var sourceLat = DegreesToRadians(sourceLatitude);
        var targetLat = DegreesToRadians(targetLatitude);
        var latitudeDelta = targetLat - sourceLat;
        var longitudeDelta = DegreesToRadians(targetLongitude - sourceLongitude);
        var haversine =
            Math.Sin(latitudeDelta / 2) * Math.Sin(latitudeDelta / 2)
            + Math.Cos(sourceLat)
                * Math.Cos(targetLat)
                * Math.Sin(longitudeDelta / 2)
                * Math.Sin(longitudeDelta / 2);
        return EarthRadiusKm * 2 * Math.Asin(Math.Min(1, Math.Sqrt(haversine)));
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180;

    private record LinkPair(Guid From, Guid To);

    private record LinkRow(
        Guid FromNodeId,
        Guid? ToNodeId,
        Guid? ListenerId,
        LinkEvidenceKind Evidence,
        byte[]? FirstHopPrefix,
        Instant Start,
        long Receptions,
        Instant FirstAt,
        Instant LastAt
    );

    private record NodeRow(Guid Id, Point? Location, Guid? LatestAdvertPacketId);

    private record LocationProof(PacketPayloadFactsDto? Facts, AdvertSignatureStatus Status);

    private record PositionedNode(double Latitude, double Longitude, string Source);

    private record HourObservation(
        Instant Start,
        long Receptions,
        Instant FirstAt,
        LinkEvidenceKind Evidence
    );

    // One recent day has at most 24 hours per directed pair. Multiple evidence kinds
    // and prefix widths resolving to the same receiver share those hours: active
    // hours are distinct UTC hours and receptions are summed. The presentation
    // evidence is the kind active for the most hours, then the earliest.
    private class Accumulator
    {
        private readonly List<HourObservation> hours = [];

        public Instant FirstObserved { get; private set; } = Instant.MaxValue;

        public Instant LastObserved { get; private set; } = Instant.MinValue;

        public long Receptions => hours.Sum(hour => hour.Receptions);

        public int ActiveHours =>
            hours
                .GroupBy(hour => hour.Start)
                .Count(group => group.Sum(hour => hour.Receptions) > 0);

        public LinkEvidenceKind Evidence =>
            hours
                .GroupBy(hour => hour.Evidence)
                .OrderByDescending(group => group.Select(hour => hour.Start).Distinct().Count())
                .ThenBy(group => group.Min(hour => hour.FirstAt))
                .ThenBy(group => group.Key)
                .First()
                .Key;

        public void Include(
            Instant start,
            long receptions,
            Instant firstAt,
            Instant lastAt,
            LinkEvidenceKind evidence
        )
        {
            hours.Add(new(start, receptions, firstAt, evidence));
            FirstObserved = Instant.Min(FirstObserved, firstAt);
            LastObserved = Instant.Max(LastObserved, lastAt);
        }
    }
}
