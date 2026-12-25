using System.Data;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A repeater that disappears most nights and returns after sunrise deserves a closer
// look. The detector compares seven completed nights of hourly forwarding and verified
// adverts, requires the same overnight silence on several nights, and only reports it
// when the usual listeners show that the nights themselves were observed. A single
// maintenance window, a listener outage and infrequent but regular adverts stay
// separate, and missing hours never close an occurrence as recovery.
public class NightGapManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : INightGapManager
{
    // One batch is one unit of work with one pair of coordination locks, so the
    // network-wide identity lock is never held for the whole repeater catalogue.
    private const int BatchSize = 256;

    // A pattern is one week of nights. Three quiet nights is recurring, while five
    // fully observed nights keep a fragmented observation history from looking like
    // one. A night with even one unknown hour cannot prove silence or recovery.
    private const int NightCount = 7;
    private const int MinimumAffectedNights = 3;
    private const int MinimumCoveredNights = 5;

    // A covered night needs every one of its whole hours complete and listener-observed.
    // A short polar night cannot establish a nightly pattern.
    private const int MinimumCoveredNightHours = 6;

    // Recovery needs several covered nights with repeater activity on both sides of
    // the darkest point. Silence from every repeater is never a recovery.
    private const int MinimumNormalNights = 3;

    // One advert heard once does not make a listener usual. A usual listener must
    // have heard this repeater's adverts on more than one night.
    private const int MinimumUsualListenerNights = 2;

    // Silence must be prolonged and must span the darkest part of the night. It must
    // also last materially longer than this repeater's observed advert cadence, so
    // regular eight-hour adverts are not mistaken for a failure.
    private const int MinimumSilentHours = 4;
    private const double CadenceFactor = 1.5;

    // Counts around an affected night include the evening before sunset and the
    // morning after sunrise, so a returning repeater is described as a whole.
    private static readonly Duration BeforeWindow = Duration.FromHours(3);
    private static readonly Duration AfterWindow = Duration.FromHours(3);

    // Without a usable position the comparison still runs, but on a fixed UTC night
    // window and with the fallback labelled on the occurrence.
    private const int FallbackSunsetMinutes = 20 * 60;
    private const int FallbackSunriseMinutes = 6 * 60;

    // NOAA's solar position approximation is accurate enough to place a night boundary
    // within a few minutes at mid latitudes, and refuses polar day and night.
    private const double SolarZenithDegrees = 90.833;
    private const double RadiansPerDegree = Math.PI / 180;
    private const double DegreesPerRadian = 180 / Math.PI;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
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
            var nodes = await CandidatesAsync(evidence, after, cancellationToken);
            if (nodes.Length == 0)
            {
                break;
            }
            await EvaluateAsync(database, evidence, nodes, end, now, cancellationToken);
            await database.SaveChangesAsync(cancellationToken);
            await snapshot.CommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            after = nodes[^1].Id;
            if (nodes.Length < BatchSize)
            {
                break;
            }
        }
    }

    // Keyset paging over the stable candidate identifiers. Only a signed repeater role
    // can produce verified adverts. An observer sharing the key is not a repeater, and
    // moderation removes the identity from statistical participation entirely.
    private static async Task<Snapshot[]> CandidatesAsync(
        TrackingDbContext database,
        Guid? after,
        CancellationToken cancellationToken
    )
    {
        var query = database
            .MeshNodes.AsNoTracking()
            .Where(node =>
                node.Role == NodeRole.Repeater
                && node.AdvertMetadataTimestamp != null
                && !database.Observers.Any(observer => observer.PublicKey == node.PublicKey)
                && !database.IdentityPolicies.Any(policy => policy.PublicKey == node.PublicKey)
            );
        if (after is { } cursor)
        {
            query = query.Where(node => node.Id > cursor);
        }
        return await query
            .OrderBy(node => node.Id)
            .Take(BatchSize)
            .Select(node => new Snapshot(node.Id, node.Location))
            .ToArrayAsync(cancellationToken);
    }

    private async Task EvaluateAsync(
        TrackingDbContext database,
        TrackingDbContext evidence,
        Snapshot[] nodes,
        Instant end,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        var plans = new List<Plan>(nodes.Length);
        foreach (var node in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nights = Nights(end, node.Location, out var solar);
            if (nights.Length == 0)
            {
                continue;
            }
            plans.Add(new Plan(node.Id, solar, nights));
        }
        var nodeIds = plans.Select(plan => plan.NodeId).ToArray();
        // An occurrence is refreshed even when the current window has become
        // unreadable. Only an open occurrence under the active prefix policy is ours.
        var open =
            nodeIds.Length == 0
                ? new Dictionary<Guid, NightGapFinding>()
                : await database
                    .NightGapFindings.Where(finding =>
                        finding.Open == true
                        && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                        && nodeIds.Contains(finding.NodeId)
                    )
                    .ToDictionaryAsync(finding => finding.NodeId, cancellationToken);
        if (plans.Count == 0)
        {
            MarkUnavailable(open.Values, nodes, now);
            return;
        }
        var batchFrom = plans.Min(plan => plan.Nights.Min(night => night.ComparisonFrom));
        var batchTo = plans.Max(plan => plan.Nights.Max(night => night.ComparisonTo));
        // Only hours summarised with the active prefix policy can be compared. A pruned
        // hour can never be rebuilt, and an hour with late detail is incomplete, so
        // neither may turn missing detail into silence or recovery.
        var complete = (
            await TrafficCoverage
                .Complete(evidence)
                .Where(hour =>
                    hour.Start >= batchFrom
                    && hour.Start < batchTo
                    && hour.MinimumHopPrefixBytes == hops.MinimumBytes
                    && hour.LinksCompletedAt != null
                    && !evidence.TrafficPruningHours.Any(pruned => pruned.Start == hour.Start)
                )
                .Select(hour => hour.Start)
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
        // Every reading is restricted to the completed, policy-matching hours, including
        // the evening before and the morning after. A late or pruned hour cannot become
        // forwarding, an advert, listener coverage or a return.
        var forwardingRows = (
            await evidence
                .RelayTrafficHours.AsNoTracking()
                .Where(row =>
                    nodeIds.Contains(row.NodeId)
                    && row.Start >= batchFrom
                    && row.Start < batchTo
                    && row.NonAdvertPayloads > 0
                )
                .Select(row => new NodeHour(row.NodeId, row.Start))
                .ToArrayAsync(cancellationToken)
        ).Where(row => complete.Contains(row.Start));
        var forwarding = forwardingRows
            .GroupBy(row => row.NodeId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Start).ToHashSet());
        // A verified advert heard from this repeater is repeater activity whether it
        // names a listener or only a first hop. The listener association itself must
        // still come from a direct advert, not a one-off prefix match.
        var advertRows = (
            await evidence
                .LinkTrafficHours.AsNoTracking()
                .Where(row =>
                    (
                        row.Evidence == LinkEvidenceKind.DirectAdvert
                        || row.Evidence == LinkEvidenceKind.AdvertFirstHop
                    )
                    && row.Receptions > 0
                    && nodeIds.Contains(row.FromNodeId)
                    && row.Start >= batchFrom
                    && row.Start < batchTo
                )
                .Select(row => new AdvertHour(
                    row.FromNodeId,
                    row.Start,
                    row.Evidence,
                    row.ListenerId
                ))
                .ToArrayAsync(cancellationToken)
        ).Where(row => complete.Contains(row.Start));
        var adverts = advertRows
            .GroupBy(row => row.NodeId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.Start).ToHashSet());
        var usual = advertRows
            .Where(row => row.Evidence == LinkEvidenceKind.DirectAdvert && row.ListenerId != null)
            .GroupBy(row => row.NodeId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .GroupBy(row => row.ListenerId!.Value)
                        .Where(listener =>
                            listener.Select(row => row.Start.InUtc().Date).Distinct().Count()
                            >= MinimumUsualListenerNights
                        )
                        .Select(listener => listener.Key)
                        .ToArray()
            );
        var listenerIds = usual.Values.SelectMany(ids => ids).Distinct().ToArray();
        // An hour is observed only when a usual listener is visible in its completed
        // observer summary or through a verified advert it heard. A listener that kept
        // hearing the mesh proves the night was observed even when this repeater was
        // silent, and a missing summary leaves the hour unknown instead of quiet.
        var summaries = (
            listenerIds.Length == 0
                ? Array.Empty<ListenerHour>()
                : await evidence
                    .ObserverTrafficHours.AsNoTracking()
                    .Where(row =>
                        listenerIds.Contains(row.ObserverId)
                        && row.Start >= batchFrom
                        && row.Start < batchTo
                    )
                    .Select(row => new ListenerHour(row.ObserverId, row.Start))
                    .ToArrayAsync(cancellationToken)
        ).Where(row => complete.Contains(row.Start));
        var hearings = (
            listenerIds.Length == 0
                ? Array.Empty<ListenerHour>()
                : await evidence
                    .LinkTrafficHours.AsNoTracking()
                    .Where(row =>
                        row.Evidence == LinkEvidenceKind.DirectAdvert
                        && row.ListenerId != null
                        && listenerIds.Contains(row.ListenerId.Value)
                        && row.Start >= batchFrom
                        && row.Start < batchTo
                    )
                    .Select(row => new ListenerHour(row.ListenerId!.Value, row.Start))
                    .ToArrayAsync(cancellationToken)
        ).Where(row => complete.Contains(row.Start));
        var summarySet = summaries.Select(row => (row.ListenerId, row.Start)).ToHashSet();
        var hearingSet = hearings.Select(row => (row.ListenerId, row.Start)).ToHashSet();
        foreach (var plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = open.GetValueOrDefault(plan.NodeId);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var nodeForwarding = forwarding.GetValueOrDefault(plan.NodeId) ?? [];
            var nodeAdverts = adverts.GetValueOrDefault(plan.NodeId) ?? [];
            var nodeListeners = usual.GetValueOrDefault(plan.NodeId) ?? [];
            // The repeater's own advert cadence is the normal interval between signs
            // of life. A silent run no longer than that cadence is ordinary timing.
            var cadenceTicks = AdvertCadence(
                nodeAdverts,
                plan.Nights.SelectMany(night => night.ComparisonStarts).ToHashSet()
            );
            var periods = new List<NightGapPeriod>(NightCount);
            var coveredNights = 0;
            var normalNights = 0;
            foreach (var night in plan.Nights)
            {
                var observed = night
                    .ComparisonStarts.Where(hour =>
                        complete.Contains(hour)
                        && ListenerObserved(nodeListeners, hour, summarySet, hearingSet)
                    )
                    .ToHashSet();
                // Every hour of the night must be known and observed. Six of sixteen
                // hours cannot prove that the rest of the night was silent.
                if (
                    night.Hours.Length < MinimumCoveredNightHours
                    || night.Hours.Any(hour => !observed.Contains(hour))
                )
                {
                    continue;
                }
                coveredNights++;
                // Earlier healthy nights are not evidence that the pattern ended.
                // Count a corrected affected night or one after the last gap.
                if (
                    finding != null
                    && (
                        night.Sunset > finding.Periods[^1].Sunset
                        || finding.Periods.Any(p => p.Sunset == night.Sunset)
                    )
                    && NormalNight(night, nodeForwarding, nodeAdverts)
                )
                {
                    normalNights++;
                }
                var run = SilentRun(night.Hours, observed, nodeForwarding, nodeAdverts);
                if (run is not { Length: >= MinimumSilentHours })
                {
                    continue;
                }
                var silentFrom = run[0];
                var runEnd = run[^1] + Duration.FromHours(1);
                // A return must be reached through known, observed hours. A missing hour
                // between the silence and the first activity cannot be bridged.
                if (
                    Return(night, runEnd, observed, nodeForwarding, nodeAdverts) is not { } returned
                )
                {
                    continue;
                }
                // The covered silent run itself must span the darkest part of the night,
                // so a quiet evening and a single missed advert never become a gap.
                var middle = Middle(night.Sunset, night.Sunrise);
                if (silentFrom > middle || runEnd <= middle)
                {
                    continue;
                }
                // A run that fits inside the usual advert cadence is normal timing,
                // not a nightly disappearance.
                if (
                    cadenceTicks is not { } cadence
                    || returned.ToUnixTimeTicks() - silentFrom.ToUnixTimeTicks()
                        <= cadence * CadenceFactor
                )
                {
                    continue;
                }
                // Genuine activity must fall before the silence and after the return.
                // Adverts alone would only repeat the same missing evidence.
                var before = night.ComparisonStarts.Any(hour =>
                    hour < silentFrom && nodeForwarding.Contains(hour)
                );
                var after = night.ComparisonStarts.Any(hour =>
                    hour >= returned && nodeForwarding.Contains(hour)
                );
                if (!before || !after)
                {
                    continue;
                }
                periods.Add(
                    new NightGapPeriod
                    {
                        Sunset = night.Sunset,
                        Sunrise = night.Sunrise,
                        SilentFrom = silentFrom,
                        ReturnedAt = returned,
                        ForwardingHours = night.ComparisonStarts.Count(nodeForwarding.Contains),
                        AdvertHours = night.ComparisonStarts.Count(nodeAdverts.Contains),
                        ReportingObservers = nodeListeners.Count(listener =>
                            night.ComparisonStarts.Any(hour =>
                                summarySet.Contains((listener, hour))
                                || hearingSet.Contains((listener, hour))
                            )
                        ),
                    }
                );
            }
            var sufficient = coveredNights >= MinimumCoveredNights;
            var recurring = periods.Count >= MinimumAffectedNights;
            var affirmed = normalNights >= MinimumNormalNights;
            periods.Sort((left, right) => left.Sunset.CompareTo(right.Sunset));
            if (finding is null)
            {
                // Partial hours or a single maintenance window cannot open an occurrence.
                if (!sufficient || !recurring)
                {
                    continue;
                }
                database.NightGapFindings.Add(
                    new NightGapFinding
                    {
                        Id = GuidV7.Create(clock),
                        NodeId = plan.NodeId,
                        Open = true,
                        DetectedAt = now,
                        CheckedAt = now,
                        AffectedNights = periods.Count,
                        CoveredNights = coveredNights,
                        MinimumHopPrefixBytes = hops.MinimumBytes,
                        CoverageUnknown = false,
                        Solar = plan.Solar,
                        Periods = periods,
                    }
                );
                continue;
            }
            finding.CheckedAt = now;
            // Missing summaries or missing nights leave the last confident pattern in
            // place. They are never a recovery and never a fresh occurrence.
            if (!sufficient)
            {
                finding.CoverageUnknown = true;
                continue;
            }
            finding.CoverageUnknown = false;
            if (recurring)
            {
                finding.Open = true;
                finding.Solar = plan.Solar;
                finding.CoveredNights = coveredNights;
                finding.AffectedNights = periods.Count;
                finding.Periods = periods;
                continue;
            }
            // A pattern that merely stops is not a recovery. Several covered nights must
            // show repeater activity across the night itself, and the confirmed periods
            // stay for history.
            if (affirmed)
            {
                finding.Open = null;
                finding.RecoveredAt = now;
            }
            else
            {
                // A fully observed silent week leaves the warning unresolved,
                // but it is not a listener outage.
                finding.CoverageUnknown = coveredNights < NightCount;
            }
        }
    }

    private static void MarkUnavailable(
        IEnumerable<NightGapFinding> open,
        Snapshot[] nodes,
        Instant now
    )
    {
        var ids = nodes.Select(node => node.Id).ToHashSet();
        foreach (var finding in open)
        {
            if (ids.Contains(finding.NodeId) && finding.CheckedAt <= now)
            {
                finding.CheckedAt = now;
                finding.CoverageUnknown = true;
            }
        }
    }

    private static bool ListenerObserved(
        Guid[] listeners,
        Instant hour,
        HashSet<(Guid ListenerId, Instant Start)> summaries,
        HashSet<(Guid ListenerId, Instant Start)> hearings
    ) =>
        listeners.Any(listener =>
            summaries.Contains((listener, hour)) || hearings.Contains((listener, hour))
        );

    // Normal overnight activity is repeater evidence on both sides of the darkest
    // point. A night that carried nothing is an unresolved silence, not a recovery.
    private static bool NormalNight(
        NightWindow night,
        HashSet<Instant> forwarding,
        HashSet<Instant> adverts
    )
    {
        var middle = Middle(night.Sunset, night.Sunrise);
        var before = night.Hours.Any(hour =>
            hour < middle && (forwarding.Contains(hour) || adverts.Contains(hour))
        );
        var after = night.Hours.Any(hour =>
            hour >= middle && (forwarding.Contains(hour) || adverts.Contains(hour))
        );
        var centralHour = HistoryRetention.Hour(middle);
        return before
            && after
            && (forwarding.Contains(centralHour) || adverts.Contains(centralHour));
    }

    // The first returned activity after a silent run. Every hour between the run and
    // that activity must be known and observed, so a missing hour is never bridged.
    private static Instant? Return(
        NightWindow night,
        Instant runEnd,
        HashSet<Instant> observed,
        HashSet<Instant> forwarding,
        HashSet<Instant> adverts
    )
    {
        foreach (var hour in night.ComparisonStarts)
        {
            if (hour < runEnd)
            {
                continue;
            }
            if (!observed.Contains(hour))
            {
                return null;
            }
            if (forwarding.Contains(hour) || adverts.Contains(hour))
            {
                return hour;
            }
        }
        return null;
    }

    // The longest contiguous run of known, quiet hours. An unreadable hour breaks the
    // run, because missing detail is not evidence of silence.
    private static Instant[]? SilentRun(
        Instant[] hours,
        HashSet<Instant> covered,
        HashSet<Instant> forwarding,
        HashSet<Instant> adverts
    )
    {
        Instant[]? best = null;
        var current = new List<Instant>();
        foreach (var hour in hours)
        {
            var silent =
                covered.Contains(hour) && !forwarding.Contains(hour) && !adverts.Contains(hour);
            if (silent)
            {
                current.Add(hour);
                continue;
            }
            if (best is null || current.Count > best.Length)
            {
                best = current.ToArray();
            }
            current.Clear();
        }
        if (best is null || current.Count > best.Length)
        {
            best = current.ToArray();
        }
        return best is { Length: > 0 } ? best : null;
    }

    // Median interval between this repeater's verified advert hours inside its own
    // comparison window. Fewer than two observations have no cadence, so no gap is
    // proven from them.
    private static long? AdvertCadence(HashSet<Instant> adverts, HashSet<Instant> comparisonStarts)
    {
        var starts = adverts.Where(comparisonStarts.Contains).Order().ToArray();
        if (starts.Length < 2)
        {
            return null;
        }
        var intervals = new List<long>(starts.Length - 1);
        for (var index = 1; index < starts.Length; index++)
        {
            intervals.Add(starts[index].ToUnixTimeTicks() - starts[index - 1].ToUnixTimeTicks());
        }
        intervals.Sort();
        var middle = intervals.Count / 2;
        return intervals.Count % 2 == 1
            ? intervals[middle]
            : (intervals[middle - 1] + intervals[middle]) / 2;
    }

    private static Instant Middle(Instant sunset, Instant sunrise) =>
        Instant.FromUnixTimeTicks(
            sunset.ToUnixTimeTicks() + (sunrise.ToUnixTimeTicks() - sunset.ToUnixTimeTicks()) / 2
        );

    // Seven completed nights ending at the most recent sunrise before the last
    // completed hour. A usable position switches the whole comparison to solar
    // boundaries; any unsupported position or polar night uses the UTC fallback.
    private static NightWindow[] Nights(Instant end, Point? location, out bool solar)
    {
        if (
            Usable(location, out var latitude, out var longitude)
            && TrySolarNights(end, latitude, longitude, out var nights)
        )
        {
            solar = true;
            return nights;
        }
        solar = false;
        return FallbackNights(end);
    }

    private static NightWindow[] FallbackNights(Instant end)
    {
        var nights = new List<NightWindow>(NightCount);
        var date = end.InUtc().Date;
        for (var offset = 0; offset < NightCount + 1 && nights.Count < NightCount; offset++)
        {
            var sunriseDate = date.PlusDays(-offset);
            var sunrise = At(sunriseDate, FallbackSunriseMinutes);
            if (sunrise > end)
            {
                continue;
            }
            nights.Add(
                new Window(At(sunriseDate.PlusDays(-1), FallbackSunsetMinutes), sunrise).Build()
            );
        }
        return [.. nights];
    }

    private static bool TrySolarNights(
        Instant end,
        double latitude,
        double longitude,
        out NightWindow[] nights
    )
    {
        var result = new List<NightWindow>(NightCount);
        var date = end.InUtc().Date;
        for (var offset = 0; offset < NightCount + 1 && result.Count < NightCount; offset++)
        {
            var sunriseDate = date.PlusDays(-offset);
            if (
                !TrySolarNight(
                    sunriseDate.PlusDays(-1),
                    sunriseDate,
                    latitude,
                    longitude,
                    out var sunset,
                    out var sunrise
                )
            )
            {
                nights = [];
                return false;
            }
            if (sunrise > end)
            {
                continue;
            }
            result.Add(new Window(sunset, sunrise).Build());
        }
        nights = [.. result];
        return nights.Length == NightCount;
    }

    private static bool TrySolarNight(
        LocalDate sunsetDate,
        LocalDate sunriseDate,
        double latitude,
        double longitude,
        out Instant sunset,
        out Instant sunrise
    )
    {
        sunset = default;
        sunrise = default;
        if (
            !SolarEvent(sunsetDate, latitude, longitude, sunset: true, out var sunsetMinutes)
            || !SolarEvent(sunriseDate, latitude, longitude, sunset: false, out var sunriseMinutes)
        )
        {
            return false;
        }
        sunset = At(sunsetDate, sunsetMinutes);
        sunrise = At(sunriseDate, sunriseMinutes);
        return sunrise > sunset && sunrise - sunset <= Duration.FromHours(24);
    }

    // NOAA's approximation. The hour angle is undefined during polar day or night, so
    // that night is unsupported rather than a guessed boundary.
    private static bool SolarEvent(
        LocalDate date,
        double latitude,
        double longitude,
        bool sunset,
        out double minutes
    )
    {
        minutes = 0;
        var gamma = 2 * Math.PI / 365 * (date.DayOfYear - 1);
        var equationOfTime =
            229.18
            * (
                0.000075
                + 0.001868 * Math.Cos(gamma)
                - 0.032077 * Math.Sin(gamma)
                - 0.014615 * Math.Cos(2 * gamma)
                - 0.040849 * Math.Sin(2 * gamma)
            );
        var declination =
            0.006918
            - 0.399912 * Math.Cos(gamma)
            + 0.070257 * Math.Sin(gamma)
            - 0.006758 * Math.Cos(2 * gamma)
            + 0.000907 * Math.Sin(2 * gamma)
            - 0.002697 * Math.Cos(3 * gamma)
            + 0.00148 * Math.Sin(3 * gamma);
        var latitudeRadians = latitude * RadiansPerDegree;
        var cosine =
            Math.Cos(SolarZenithDegrees * RadiansPerDegree)
                / (Math.Cos(latitudeRadians) * Math.Cos(declination))
            - Math.Tan(latitudeRadians) * Math.Tan(declination);
        if (!double.IsFinite(cosine) || cosine is < -1 or > 1)
        {
            return false;
        }
        var hourAngle = Math.Acos(cosine) * DegreesPerRadian;
        var signedAngle = sunset ? -hourAngle : hourAngle;
        minutes = 720 - 4 * (longitude + signedAngle) - equationOfTime;
        return double.IsFinite(minutes);
    }

    private static Instant At(LocalDate date, double minutes) =>
        Instant.FromUtc(date.Year, date.Month, date.Day, 0, 0)
        + Duration.FromMinutes((long)Math.Round(minutes));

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

    private record Snapshot(Guid Id, Point? Location);

    private record Plan(Guid NodeId, bool Solar, NightWindow[] Nights);

    private record NightWindow(
        Instant Sunset,
        Instant Sunrise,
        Instant ComparisonFrom,
        Instant ComparisonTo,
        Instant[] Hours,
        Instant[] ComparisonStarts
    );

    // Hours that a night comparison reads. The night itself is the contiguous set of
    // fully covered whole hours between the boundaries; the wider comparison adds the
    // evening before and the morning after.
    private record Window(Instant Sunset, Instant Sunrise)
    {
        public NightWindow Build()
        {
            var hours = new List<Instant>();
            var first = HistoryRetention.Hour(Sunset);
            if (first < Sunset)
            {
                first += Duration.FromHours(1);
            }
            for (
                var start = first;
                start + Duration.FromHours(1) <= Sunrise;
                start += Duration.FromHours(1)
            )
            {
                hours.Add(start);
            }
            var comparisonFrom = HistoryRetention.Hour(Sunset) - BeforeWindow;
            var comparisonTo = HistoryRetention.Hour(Sunrise) + AfterWindow;
            var comparison = new List<Instant>();
            for (var start = comparisonFrom; start < comparisonTo; start += Duration.FromHours(1))
            {
                comparison.Add(start);
            }
            return new(Sunset, Sunrise, comparisonFrom, comparisonTo, [.. hours], [.. comparison]);
        }
    }

    private record NodeHour(Guid NodeId, Instant Start);

    private record AdvertHour(
        Guid NodeId,
        Instant Start,
        LinkEvidenceKind Evidence,
        Guid? ListenerId
    );

    private record ListenerHour(Guid ListenerId, Instant Start);
}
