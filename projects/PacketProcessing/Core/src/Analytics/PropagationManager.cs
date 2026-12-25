using System.Data;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Core.Analytics.DistantLinkManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

// Several unusual long-distance links appearing together are one observation, not a
// confirmed cause. Tropospheric ducting is only one possible explanation. The
// detector groups the links already recorded by the distant link detector, keeps one
// event per group, and never changes the original link assessments.
public class PropagationManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : IPropagationManager
{
    private static readonly Duration RecentWindow = Duration.FromHours(24);
    private static readonly Duration BaselineWindow = Duration.FromHours(168);

    // A group is one short appearance: every participating link was first seen within
    // this window. Links first seen on different days are separate observations.
    private static readonly Duration GroupingWindow = Duration.FromHours(3);

    // Three distinct physical links are the minimum evidence. Repeated receptions of
    // one link, and the reverse direction of the same link, never count as another.
    private const int MinimumLinks = 3;

    // Corresponding ends must sit around one common area. The far ends may be far
    // apart; the shared end is what makes the links one event.
    private const double CommonAnchorKm = 50;

    // An event ends only after a complete covered day without any participating link.
    // A gap or a pruned hour leaves the end unknown instead of ending the event.
    private const int MinimumRecentCoveredHours = 24;

    // A newly connected observer is only reported when the preceding week is readable
    // enough to show that the listener was absent before.
    private const int MinimumBaselineCoveredHours = 126;

    // A position change is reported only when the stored position moved materially.
    // Small advert jitter is not a change in reported position.
    private const double PositionChangeKm = 1;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var recentFrom = end - RecentWindow;
        var baselineFrom = recentFrom - BaselineWindow;
        // Delivery and maintenance create one context per unit of work. This check is
        // one unit of work and must not share change tracking with either.
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
        // Coverage comes from one repeatable snapshot taken after the gates. Hours
        // that change after this point are seen by the next check instead.
        await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await evidence.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        // Only hours summarised with the active prefix policy can be compared. A pruned
        // hour can never be rebuilt, and an hour with late detail is incomplete, so
        // neither may turn missing detail into a new observation or an ended event.
        var covered = await TrafficCoverage
            .LinkHours(evidence, baselineFrom, end, hops.MinimumBytes)
            .ToArrayAsync(cancellationToken);
        var recentCovered = covered.Count(start => start >= recentFrom);
        var baselineCovered = covered.Length - recentCovered;
        // An event stays in the catalogue while it is open, even when its hours have
        // already been pruned. Only events under the active prefix policy are ours.
        var openEvents = await database
            .PropagationFindings.Include(finding => finding.Members)
                .ThenInclude(member => member.Finding)
            .Where(finding =>
                finding.RecoveredAt == null && finding.MinimumHopPrefixBytes == hops.MinimumBytes
            )
            .ToArrayAsync(cancellationToken);
        // Active links are the links whose latest known observation still falls inside
        // the recent covered day. A still open link whose observation has aged out is
        // cessation evidence, not a member that keeps the event alive.
        var activeFindings = await database
            .DistantLinkFindings.Where(finding =>
                finding.Open == true
                && finding.HistoryUnknown == false
                && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                && finding.LastObserved >= recentFrom
            )
            .ToArrayAsync(cancellationToken);
        var restricted = await database
            .RestrictedNodes.Select(node => node.Id)
            .ToHashSetAsync(cancellationToken);
        var activePairs = ActivePairs(activeFindings, restricted);
        var findings = activeFindings.ToDictionary(finding => finding.Id);
        foreach (var member in openEvents.SelectMany(finding => finding.Members))
        {
            findings.TryAdd(member.FindingId, member.Finding);
        }
        var nodeIds = findings
            .Values.SelectMany(finding => new[] { finding.FromNodeId, finding.ToNodeId })
            .Distinct()
            .ToArray();
        var nodes = await NodePositionsAsync(evidence, nodeIds, cancellationToken);
        var newCoverage = await NewCoverageAsync(
            evidence,
            covered,
            recentFrom,
            baselineCovered,
            nodeIds,
            restricted,
            cancellationToken
        );
        var priorPositions = await PriorPositionsAsync(database, nodeIds, cancellationToken);
        var priorAppearances = await PriorAppearancesAsync(
            database,
            findings.Keys.ToArray(),
            cancellationToken
        );
        var observedAfterEnd = await ObservedAfterEndAsync(
            evidence,
            covered,
            recentFrom,
            findings.Values,
            priorAppearances,
            cancellationToken
        );
        // A restricted member is not an active reservation: it cannot keep a pair
        // away from a visible group.
        var assignedPairs = new HashSet<LinkPair>();
        foreach (var finding in openEvents)
        {
            foreach (var member in finding.Members)
            {
                if (
                    !restricted.Contains(member.Finding.FromNodeId)
                    && !restricted.Contains(member.Finding.ToNodeId)
                )
                {
                    assignedPairs.Add(LinkPair.Of(member.Finding));
                }
            }
        }
        // Existing events are refreshed first so their members and stored positions
        // describe the current covered evidence before a new link is attached.
        foreach (
            var finding in openEvents
                .OrderBy(finding => finding.DetectedAt)
                .ThenBy(finding => finding.Id)
        )
        {
            if (finding.CheckedAt > now)
            {
                continue;
            }
            finding.CheckedAt = now;
            RefreshMembers(
                finding,
                activePairs,
                nodes,
                newCoverage,
                priorPositions,
                restricted,
                recentFrom
            );
            // Missing hours are never recovery. A complete covered day with no active
            // visible link is the only evidence that the event has ended. Restricted
            // members are not visible evidence and cannot prevent that cessation.
            var visible = finding
                .Members.Where(member =>
                    !restricted.Contains(member.Finding.FromNodeId)
                    && !restricted.Contains(member.Finding.ToNodeId)
                )
                .ToArray();
            var active = visible.Any(member =>
                member.Finding.Open == true && member.Finding.LastObserved >= recentFrom
            );
            var verified =
                visible.Length > 0
                && visible.All(member =>
                    member.Finding.HistoryUnknown == false
                    && nodes.ContainsKey(member.Finding.FromNodeId)
                    && nodes.ContainsKey(member.Finding.ToNodeId)
                );
            if (!active && verified && recentCovered >= MinimumRecentCoveredHours)
            {
                finding.RecoveredAt = now;
            }
        }
        // Links that are not part of an open event can extend one while it is still
        // within the same short appearance, or start a new event together.
        var candidates = Candidates(
                activePairs.Values,
                nodes,
                assignedPairs,
                priorAppearances,
                observedAfterEnd,
                restricted
            )
            .ToList();
        foreach (
            var finding in openEvents
                .OrderBy(finding => finding.DetectedAt)
                .ThenBy(finding => finding.Id)
        )
        {
            if (finding.CheckedAt > now || finding.RecoveredAt != null)
            {
                continue;
            }
            foreach (var candidate in candidates.ToArray())
            {
                if (!Attaches(finding, candidate, restricted))
                {
                    continue;
                }
                finding.Members.Add(
                    BuildMember(finding.Id, candidate, newCoverage, priorPositions)
                );
                assignedPairs.Add(candidate.Pair);
                candidates.Remove(candidate);
            }
        }
        foreach (var group in Groups(candidates))
        {
            var finding = new PropagationFinding
            {
                Id = GuidV7.Create(clock),
                DetectedAt = now,
                CheckedAt = now,
                MinimumHopPrefixBytes = hops.MinimumBytes,
            };
            foreach (var candidate in group)
            {
                finding.Members.Add(
                    BuildMember(finding.Id, candidate, newCoverage, priorPositions)
                );
            }
            database.PropagationFindings.Add(finding);
        }
        await database.SaveChangesAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // A member keeps the observation's first time for this appearance. A recurrence
    // may reuse a link that stayed open, so only a new observation after the ended
    // appearance counts. The earliest covered post-end listening time is the real
    // sighting; the latest observation is only the fallback timestamp.
    private static Candidate[] Candidates(
        IEnumerable<DistantLinkFinding> findings,
        Dictionary<Guid, NodePosition> nodes,
        HashSet<LinkPair> assignedPairs,
        Dictionary<Guid, PriorAppearance> priorAppearances,
        ObservedRow[] observedAfterEnd,
        HashSet<Guid> restricted
    ) =>
        [
            .. findings
                .Where(finding =>
                    finding.Open == true
                    && finding.HistoryUnknown == false
                    && !assignedPairs.Contains(LinkPair.Of(finding))
                    && !restricted.Contains(finding.FromNodeId)
                    && !restricted.Contains(finding.ToNodeId)
                    && nodes.ContainsKey(finding.FromNodeId)
                    && nodes.ContainsKey(finding.ToNodeId)
                )
                .GroupBy(finding => LinkPair.Of(finding))
                .Select(group =>
                    group
                        .OrderByDescending(finding => finding.Receptions)
                        .ThenBy(finding => finding.FirstObserved)
                        .ThenBy(finding => finding.Id)
                        .First()
                )
                .Select(finding =>
                {
                    var pair = LinkPair.Of(finding);
                    var start = finding.FirstObserved;
                    if (priorAppearances.TryGetValue(finding.Id, out var prior))
                    {
                        // Only a sighting after the last known observation of the ended
                        // appearance is new evidence.
                        if (finding.LastObserved <= Instant.Max(prior.EndedAt, prior.LastObserved))
                        {
                            return null;
                        }
                        start = ObservedStart(observedAfterEnd, pair, prior.EndedAt)
                            ?? finding.LastObserved;
                    }
                    return new Candidate(
                        pair,
                        finding,
                        start,
                        nodes[finding.FromNodeId],
                        nodes[finding.ToNodeId]
                    );
                })
                .OfType<Candidate>(),
        ];

    private static Dictionary<LinkPair, DistantLinkFinding> ActivePairs(
        IEnumerable<DistantLinkFinding> findings,
        HashSet<Guid> restricted
    ) =>
        findings
            .Where(finding =>
                !restricted.Contains(finding.FromNodeId) && !restricted.Contains(finding.ToNodeId)
            )
            .GroupBy(LinkPair.Of)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .OrderByDescending(finding => finding.Receptions)
                        .ThenBy(finding => finding.FirstObserved)
                        .ThenBy(finding => finding.Id)
                        .First()
            );

    private static Instant? ObservedStart(ObservedRow[] rows, LinkPair pair, Instant endedAt)
    {
        Instant? earliest = null;
        foreach (var row in rows)
        {
            if (row.FirstAt <= endedAt || LinkPair.Of(row) != pair)
            {
                continue;
            }
            if (earliest is null || row.FirstAt < earliest)
            {
                earliest = row.FirstAt;
            }
        }
        return earliest;
    }

    private static void RefreshMembers(
        PropagationFinding finding,
        Dictionary<LinkPair, DistantLinkFinding> activePairs,
        Dictionary<Guid, NodePosition> nodes,
        HashSet<Guid> newCoverage,
        PriorPositions priorPositions,
        HashSet<Guid> restricted,
        Instant recentFrom
    )
    {
        foreach (var member in finding.Members.ToArray())
        {
            if (
                restricted.Contains(member.Finding.FromNodeId)
                || restricted.Contains(member.Finding.ToNodeId)
            )
            {
                // A restricted endpoint is not refreshed, is not an anchor and is not
                // active evidence.
                continue;
            }
            if (
                !activePairs.TryGetValue(LinkPair.Of(member.Finding), out var link)
                || link.LastObserved < recentFrom
            )
            {
                continue;
            }
            if (
                !nodes.TryGetValue(link.FromNodeId, out var from)
                || !nodes.TryGetValue(link.ToNodeId, out var to)
            )
            {
                // A position that temporarily cannot be read never rewrites the last
                // known coordinates or invents a position change.
                continue;
            }
            var changed = PositionsChanged(link, priorPositions, from, to);
            var coverage =
                newCoverage.Contains(link.FromNodeId) || newCoverage.Contains(link.ToNodeId);
            if (member.FindingId != link.Id)
            {
                // The active direction for the same physical pair may be a reverse or a
                // replacement observation. Replace the membership, but keep the event
                // and the appearance's first observation.
                finding.Members.Remove(member);
                finding.Members.Add(
                    new PropagationMember
                    {
                        PropagationId = finding.Id,
                        FindingId = link.Id,
                        Finding = link,
                        FirstObserved = member.FirstObserved,
                        LastObserved = Instant.Max(member.LastObserved, link.LastObserved),
                        ActiveHours = link.ActiveHours,
                        Receptions = link.Receptions,
                        FromArea = from.Area,
                        ToArea = to.Area,
                        FromLatitude = from.Latitude,
                        FromLongitude = from.Longitude,
                        ToLatitude = to.Latitude,
                        ToLongitude = to.Longitude,
                        CoverageChanged = member.CoverageChanged || coverage,
                        PositionsChanged = member.PositionsChanged || changed,
                    }
                );
                continue;
            }
            member.PositionsChanged |= changed;
            member.FromLatitude = from.Latitude;
            member.FromLongitude = from.Longitude;
            member.ToLatitude = to.Latitude;
            member.ToLongitude = to.Longitude;
            member.FromArea = from.Area;
            member.ToArea = to.Area;
            member.LastObserved = Instant.Max(member.LastObserved, link.LastObserved);
            member.ActiveHours = link.ActiveHours;
            member.Receptions = link.Receptions;
            member.CoverageChanged |= coverage;
        }
    }

    private static bool PositionsChanged(
        DistantLinkFinding link,
        PriorPositions priorPositions,
        NodePosition from,
        NodePosition to
    ) =>
        // Earlier findings only stored the length. New observations also detect
        // movement of either endpoint that leaves the length unchanged.
        (
            link.FromLatitude is { } lat
            && link.FromLongitude is { } lon
            && DistanceKm(lat, lon, from.Latitude, from.Longitude) > PositionChangeKm
        )
        || (
            link.ToLatitude is { } targetLat
            && link.ToLongitude is { } targetLon
            && DistanceKm(targetLat, targetLon, to.Latitude, to.Longitude) > PositionChangeKm
        )
        || Math.Abs(
            DistanceKm(from.Latitude, from.Longitude, to.Latitude, to.Longitude) - link.DistanceKm
        ) > PositionChangeKm
        || priorPositions.Changed(link, from.Latitude, from.Longitude, to.Latitude, to.Longitude);

    private static PropagationMember BuildMember(
        Guid propagationId,
        Candidate candidate,
        HashSet<Guid> newCoverage,
        PriorPositions priorPositions
    ) =>
        new()
        {
            PropagationId = propagationId,
            FindingId = candidate.Finding.Id,
            Finding = candidate.Finding,
            FirstObserved = candidate.Start,
            LastObserved = candidate.Finding.LastObserved,
            ActiveHours = candidate.Finding.ActiveHours,
            Receptions = candidate.Finding.Receptions,
            FromArea = candidate.From.Area,
            ToArea = candidate.To.Area,
            FromLatitude = candidate.From.Latitude,
            FromLongitude = candidate.From.Longitude,
            ToLatitude = candidate.To.Latitude,
            ToLongitude = candidate.To.Longitude,
            CoverageChanged =
                newCoverage.Contains(candidate.Finding.FromNodeId)
                || newCoverage.Contains(candidate.Finding.ToNodeId),
            PositionsChanged = PositionsChanged(
                candidate.Finding,
                priorPositions,
                candidate.From,
                candidate.To
            ),
        };

    // A link extends an open event only when the whole appearance still fits the short
    // grouping window and both of its corresponding ends sit near the same reference
    // link. Reversing the reference is allowed; matching only one end is not.
    private static bool Attaches(
        PropagationFinding finding,
        Candidate candidate,
        HashSet<Guid> restricted
    )
    {
        var visible = finding
            .Members.Where(member =>
                !restricted.Contains(member.Finding.FromNodeId)
                && !restricted.Contains(member.Finding.ToNodeId)
            )
            .ToArray();
        if (visible.Length == 0)
        {
            return false;
        }
        var starts = visible.Select(member => member.FirstObserved).Append(candidate.Start);
        if (starts.Max() - starts.Min() > GroupingWindow)
        {
            return false;
        }
        return Reference(visible) is { } reference
            && ReferenceMatches(reference, LinkOf(candidate));
    }

    // One participating link already in the event is the reference. It must match
    // every other visible member, so the reference is stable across reruns and
    // additions. Restricted members are never the anchor.
    private static AnchoredPair? Reference(PropagationMember[] members)
    {
        var links = members
            .OrderBy(member => member.FirstObserved)
            .ThenBy(member => member.Finding.FromNodeId)
            .ThenBy(member => member.Finding.ToNodeId)
            .Select(LinkOf)
            .ToArray();
        return links.FirstOrDefault(reference =>
            links.All(other => ReferenceMatches(reference, other))
        );
    }

    private static AnchoredPair LinkOf(PropagationMember member) =>
        new(member.FromLatitude, member.FromLongitude, member.ToLatitude, member.ToLongitude);

    private static AnchoredPair LinkOf(Candidate candidate) =>
        new(
            candidate.From.Latitude,
            candidate.From.Longitude,
            candidate.To.Latitude,
            candidate.To.Longitude
        );

    private static bool ReferenceMatches(AnchoredPair reference, AnchoredPair link) =>
        (
            DistanceKm(
                reference.FromLatitude,
                reference.FromLongitude,
                link.FromLatitude,
                link.FromLongitude
            ) <= CommonAnchorKm
            && DistanceKm(
                reference.ToLatitude,
                reference.ToLongitude,
                link.ToLatitude,
                link.ToLongitude
            ) <= CommonAnchorKm
        )
        || (
            DistanceKm(
                reference.FromLatitude,
                reference.FromLongitude,
                link.ToLatitude,
                link.ToLongitude
            ) <= CommonAnchorKm
            && DistanceKm(
                reference.ToLatitude,
                reference.ToLongitude,
                link.FromLatitude,
                link.FromLongitude
            ) <= CommonAnchorKm
        );

    // Unassigned links are grouped by chronological seed. The seed is the reference
    // link and only the bounded three-hour neighbourhood around it is scanned, so a
    // new group never rescans the whole candidate list.
    private static List<List<Candidate>> Groups(List<Candidate> candidates)
    {
        var ordered = candidates
            .OrderBy(candidate => candidate.Start)
            .ThenBy(candidate => candidate.Pair)
            .ToList();
        var used = new HashSet<Candidate>();
        var groups = new List<List<Candidate>>();
        for (var seedIndex = 0; seedIndex < ordered.Count; seedIndex++)
        {
            var seed = ordered[seedIndex];
            if (used.Contains(seed))
            {
                continue;
            }
            var reference = LinkOf(seed);
            var low = seedIndex;
            while (low > 0 && ordered[low - 1].Start >= seed.Start - GroupingWindow)
            {
                low--;
            }
            var high = seedIndex;
            while (
                high + 1 < ordered.Count && ordered[high + 1].Start <= seed.Start + GroupingWindow
            )
            {
                high++;
            }
            var matches = new List<Candidate>(high - low + 1);
            var seedMatch = -1;
            for (var index = low; index <= high; index++)
            {
                var candidate = ordered[index];
                if (!used.Contains(candidate) && ReferenceMatches(reference, LinkOf(candidate)))
                {
                    if (index == seedIndex)
                    {
                        seedMatch = matches.Count;
                    }
                    matches.Add(candidate);
                }
            }
            var group = LargestWindow(matches, seedMatch);
            if (group.Count < MinimumLinks)
            {
                continue;
            }
            groups.Add(group);
            foreach (var candidate in group)
            {
                used.Add(candidate);
            }
        }
        return groups;
    }

    // The matches are already ordered by start. A sliding three-hour window keeps the
    // group short and still contains the reference link at the seed's position. Only
    // the winning bounds are tracked, so the window is copied once.
    private static List<Candidate> LargestWindow(List<Candidate> matches, int seedIndex)
    {
        var bestStart = 0;
        var bestCount = 0;
        var left = 0;
        for (var right = 0; right < matches.Count; right++)
        {
            while (matches[right].Start - matches[left].Start > GroupingWindow)
            {
                left++;
            }
            var count = right - left + 1;
            if (seedIndex < left || seedIndex > right || count <= bestCount)
            {
                continue;
            }
            // The first window of a size wins, so ties keep the earliest range.
            bestStart = left;
            bestCount = count;
        }
        return matches.GetRange(bestStart, bestCount);
    }

    // Coverage changes are per endpoint. A listener that heard an endpoint in the
    // current covered day but never in the readable preceding week is new coverage;
    // a listener that disappeared is a loss. Both can explain a changed pattern.
    // Restricted endpoints are not coverage evidence.
    private static async Task<HashSet<Guid>> NewCoverageAsync(
        TrackingDbContext database,
        Instant[] covered,
        Instant recentFrom,
        int baselineCovered,
        Guid[] nodeIds,
        HashSet<Guid> restricted,
        CancellationToken cancellationToken
    )
    {
        var changed = new HashSet<Guid>();
        if (
            baselineCovered < MinimumBaselineCoveredHours
            || nodeIds.Length == 0
            || covered.Length == 0
        )
        {
            return changed;
        }
        var rows = await database
            .LinkTrafficHours.AsNoTracking()
            .Where(row =>
                row.Evidence == LinkEvidenceKind.DirectAdvert
                && row.ListenerId != null
                && nodeIds.Contains(row.FromNodeId)
                && !restricted.Contains(row.FromNodeId)
                && covered.Contains(row.Start)
            )
            .Select(row => new ListenerRow(row.FromNodeId, row.ListenerId!.Value, row.Start))
            .ToArrayAsync(cancellationToken);
        var baseline = rows.Where(row => row.Start < recentFrom)
            .GroupBy(row => row.Endpoint)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.ListenerId).ToHashSet()
            );
        var recent = rows.Where(row => row.Start >= recentFrom)
            .GroupBy(row => row.Endpoint)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.ListenerId).ToHashSet()
            );
        foreach (var endpoint in baseline.Keys.Union(recent.Keys))
        {
            var before = baseline.GetValueOrDefault(endpoint) ?? [];
            var after = recent.GetValueOrDefault(endpoint) ?? [];
            if (!before.SetEquals(after))
            {
                changed.Add(endpoint);
            }
        }
        return changed;
    }

    // Stored member positions are the only honest earlier positions. A missing earlier
    // member is not evidence that a position changed.
    private static async Task<PriorPositions> PriorPositionsAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        CancellationToken cancellationToken
    )
    {
        if (nodeIds.Length == 0)
        {
            return new([]);
        }
        var rows = await database
            .PropagationMembers.AsNoTracking()
            .Where(member =>
                nodeIds.Contains(member.Finding.FromNodeId)
                && nodeIds.Contains(member.Finding.ToNodeId)
            )
            .Select(member => new PriorMember(
                member.Finding.FromNodeId,
                member.Finding.ToNodeId,
                member.FromLatitude,
                member.FromLongitude,
                member.ToLatitude,
                member.ToLongitude
            ))
            .ToArrayAsync(cancellationToken);
        return new(rows);
    }

    private async Task<ObservedRow[]> ObservedAfterEndAsync(
        TrackingDbContext database,
        Instant[] covered,
        Instant recentFrom,
        IEnumerable<DistantLinkFinding> findings,
        Dictionary<Guid, PriorAppearance> priorAppearances,
        CancellationToken cancellationToken
    )
    {
        var relevant = findings
            .Where(finding => priorAppearances.ContainsKey(finding.Id))
            .ToArray();
        if (relevant.Length == 0 || covered.Length == 0)
        {
            return [];
        }
        var nodeIds = relevant
            .SelectMany(finding => new[] { finding.FromNodeId, finding.ToNodeId })
            .Distinct()
            .ToArray();
        var (restricted, unique) = await PathEvidenceManager.PrefixesAsync(
            database,
            hops.MinimumBytes,
            cancellationToken
        );
        var listeners = await PathEvidenceManager.ListenersAsync(database, cancellationToken);
        var pairs = relevant.Select(LinkPair.Of).ToHashSet();
        var result = new List<ObservedRow>();
        var rows = database
            .LinkTrafficHours.AsNoTracking()
            .Where(row =>
                row.Start >= recentFrom
                && covered.Contains(row.Start)
                && row.Receptions > 0
                && nodeIds.Contains(row.FromNodeId)
            )
            .Select(row => new
            {
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                row.FirstAt,
            });
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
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
            if (direction is { To: { } to } link && pairs.Contains(LinkPair.Of(link.From, to)))
            {
                result.Add(new(link.From, to, row.FirstAt));
            }
        }
        return [.. result];
    }

    private static async Task<Dictionary<Guid, PriorAppearance>> PriorAppearancesAsync(
        TrackingDbContext database,
        Guid[] findingIds,
        CancellationToken cancellationToken
    )
    {
        if (findingIds.Length == 0)
        {
            return [];
        }
        var rows = await (
            from member in database.PropagationMembers.AsNoTracking()
            join finding in database.PropagationFindings.AsNoTracking()
                on member.PropagationId equals finding.Id
            where finding.RecoveredAt != null && findingIds.Contains(member.FindingId)
            select new PriorRow(member.FindingId, finding.RecoveredAt, member.LastObserved)
        ).ToArrayAsync(cancellationToken);
        return rows.Where(row => row.EndedAt != null)
            .GroupBy(row => row.FindingId)
            .ToDictionary(
                group => group.Key,
                group => new PriorAppearance(
                    group.Max(row => row.EndedAt!.Value),
                    group.Max(row => row.LastObserved)
                )
            );
    }

    private static async Task<Dictionary<Guid, NodePosition>> NodePositionsAsync(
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
            .Select(node => new NodeRow(
                node.Id,
                node.Location,
                node.LocationRegion == null ? null : node.LocationRegion.Name,
                node.LocationRegion == null ? null : node.LocationRegion.Code
            ))
            .ToArrayAsync(cancellationToken);
        var positions = new Dictionary<Guid, NodePosition>();
        foreach (var node in nodes)
        {
            if (!Usable(node.Location, out var latitude, out var longitude))
            {
                continue;
            }
            positions[node.Id] = new(
                latitude,
                longitude,
                Area(node.Name, node.Code, latitude, longitude)
            );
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

    private static string Area(string? name, string? code, double latitude, double longitude)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }
        if (!string.IsNullOrWhiteSpace(code))
        {
            return code;
        }
        return FormattableString.Invariant(
            $"{Math.Abs(latitude):0.0}°{(latitude >= 0 ? "N" : "S")} {Math.Abs(longitude):0.0}°{(longitude >= 0 ? "E" : "W")}"
        );
    }

    private record LinkPair(Guid Low, Guid High) : IComparable<LinkPair>
    {
        public static LinkPair Of(DistantLinkFinding finding) =>
            Of(finding.FromNodeId, finding.ToNodeId);

        public static LinkPair Of(ObservedRow row) => Of(row.FromNodeId, row.ToNodeId);

        public static LinkPair Of(Guid from, Guid to) =>
            from.CompareTo(to) <= 0 ? new(from, to) : new(to, from);

        public int CompareTo(LinkPair? other) =>
            other is null ? 1
            : Low != other.Low ? Low.CompareTo(other.Low)
            : High.CompareTo(other.High);
    }

    private record ObservedRow(Guid FromNodeId, Guid ToNodeId, Instant FirstAt);

    private record Candidate(
        LinkPair Pair,
        DistantLinkFinding Finding,
        Instant Start,
        NodePosition From,
        NodePosition To
    );

    private record NodePosition(double Latitude, double Longitude, string Area);

    private record NodeRow(Guid Id, Point? Location, string? Name, string? Code);

    private record ListenerRow(Guid Endpoint, Guid ListenerId, Instant Start);

    private record PriorMember(
        Guid FromNodeId,
        Guid ToNodeId,
        double FromLatitude,
        double FromLongitude,
        double ToLatitude,
        double ToLongitude
    );

    private record PriorRow(Guid FindingId, Instant? EndedAt, Instant LastObserved);

    private record PriorAppearance(Instant EndedAt, Instant LastObserved);

    private record AnchoredPair(
        double FromLatitude,
        double FromLongitude,
        double ToLatitude,
        double ToLongitude
    );

    // Prior history is indexed by physical pair, so a check reads only that pair's
    // earlier members while each member keeps its stored direction.
    private class PriorPositions(PriorMember[] members)
    {
        private readonly ILookup<LinkPair, PriorMember> positions = members.ToLookup(member =>
            LinkPair.Of(member.FromNodeId, member.ToNodeId)
        );

        public bool Changed(
            DistantLinkFinding finding,
            double fromLatitude,
            double fromLongitude,
            double toLatitude,
            double toLongitude
        )
        {
            foreach (var member in positions[LinkPair.Of(finding)])
            {
                var same =
                    member.FromNodeId == finding.FromNodeId && member.ToNodeId == finding.ToNodeId;
                var reversed =
                    member.FromNodeId == finding.ToNodeId && member.ToNodeId == finding.FromNodeId;
                if (
                    same
                    && (
                        DistanceKm(
                            member.FromLatitude,
                            member.FromLongitude,
                            fromLatitude,
                            fromLongitude
                        ) > PositionChangeKm
                        || DistanceKm(
                            member.ToLatitude,
                            member.ToLongitude,
                            toLatitude,
                            toLongitude
                        ) > PositionChangeKm
                    )
                )
                {
                    return true;
                }
                if (
                    reversed
                    && (
                        DistanceKm(
                            member.ToLatitude,
                            member.ToLongitude,
                            fromLatitude,
                            fromLongitude
                        ) > PositionChangeKm
                        || DistanceKm(
                            member.FromLatitude,
                            member.FromLongitude,
                            toLatitude,
                            toLongitude
                        ) > PositionChangeKm
                    )
                )
                {
                    return true;
                }
            }
            return false;
        }
    }
}
