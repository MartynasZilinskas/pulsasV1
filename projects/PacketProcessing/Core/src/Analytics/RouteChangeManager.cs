using System.Collections.Immutable;
using System.Data;
using System.Numerics;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Route = Pulsas.PacketProcessing.Core.Paths.DirectedGraph.Route;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A previously observed route can disappear, become longer or lose one of several
// first hops while both endpoints stay reachable. The detector compares the last
// complete day with the preceding week and only reports a changed pair when the
// earlier route was persistent and the current windows have enough listener
// coverage. A repeater that is genuinely gone, or an active first hop whose onward
// link disappeared, explains the affected route. Link decline cannot confirm
// directions into a missing repeater because it needs both ends active.
public class RouteChangeManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : IRouteChangeManager
{
    private static readonly Duration RecentWindow = Duration.FromHours(24);
    private static readonly Duration BaselineWindow = Duration.FromHours(168);

    // A route that appeared only briefly, or only for a few hours of the earlier
    // week, has no usual behaviour to lose.
    private const int MinimumBaselineActiveHours = 12;
    private const int MinimumBaselineActiveDays = 3;

    // Three quarters of each window must be readable from completed, policy-matching
    // hour summaries. A gap makes the route unknown instead of lost or recovered.
    private const int MinimumRecentCoveredHours = 18;
    private const int MinimumBaselineCoveredHours = 126;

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
        // Evidence comes from one repeatable snapshot taken after the gates. Hours
        // that change after this point are seen by the next check instead.
        await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await evidence.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var covered = await TrafficCoverage
            .LinkHours(evidence, baselineFrom, end, hops.MinimumBytes)
            .ToListAsync(cancellationToken);
        var recentStarts = covered.Where(start => start >= recentFrom).ToArray();
        var baselineStarts = covered.Where(start => start < recentFrom).ToArray();
        var baselineEnd = baselineStarts.Length;
        var recentCovered = recentStarts.Length >= MinimumRecentCoveredHours;
        var baselineCovered = baselineStarts.Length >= MinimumBaselineCoveredHours;
        var openFindings = await database
            .RouteChangeFindings.Where(finding =>
                finding.Open == true && finding.MinimumHopPrefixBytes == hops.MinimumBytes
            )
            .ToArrayAsync(cancellationToken);
        // A gap cannot confirm either a route change or a recovery.
        if (!recentCovered)
        {
            foreach (var finding in openFindings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (now >= finding.CheckedAt)
                {
                    finding.CheckedAt = now;
                    finding.CoverageUnknown = true;
                }
            }
            await database.SaveChangesAsync(cancellationToken);
            await snapshot.CommitAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var (restricted, unique) = await PathEvidenceManager.PrefixesAsync(
            evidence,
            hops.MinimumBytes,
            cancellationToken
        );
        var listeners = await PathEvidenceManager.ListenersAsync(evidence, cancellationToken);
        var hourIndex = new Dictionary<Instant, int>(covered.Count);
        var dayIndex = new Dictionary<LocalDate, int>();
        var dayOfHour = new int[covered.Count];
        for (var index = 0; index < covered.Count; index++)
        {
            hourIndex[covered[index]] = index;
            var date = covered[index].InUtc().Date;
            if (!dayIndex.TryGetValue(date, out var day))
            {
                dayIndex[date] = day = dayIndex.Count;
            }
            dayOfHour[index] = day;
        }
        var wordCount = (covered.Count + 63) / 64;
        var edges = new Dictionary<EdgeKey, Accumulator>();
        var directionListeners = new Dictionary<EdgeKey, HashSet<Guid>>();
        var endpointListeners = new Dictionary<Guid, HashSet<Guid>>();
        var rows = evidence
            .LinkTrafficHours.AsNoTracking()
            .Where(row => covered.Contains(row.Start))
            .Select(row => new GraphRow(
                row.FromNodeId,
                row.ToNodeId,
                row.ListenerId,
                row.Evidence,
                row.FirstHopPrefix,
                row.Start,
                row.Receptions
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
            if (direction is not { To: { } target } resolved)
            {
                continue;
            }
            if (!hourIndex.TryGetValue(row.Start, out var index))
            {
                continue;
            }
            var key = new EdgeKey(resolved.From, target);
            if (!edges.TryGetValue(key, out var accumulator))
            {
                edges[key] = accumulator = new Accumulator(wordCount);
            }
            accumulator.Include(
                index,
                row.Receptions,
                dayIndex[row.Start.InUtc().Date],
                index < baselineEnd
            );
            // A direct advert names the observer that heard the advertiser. That
            // listener covers both the endpoint and this direction.
            if (row.Evidence == LinkEvidenceKind.DirectAdvert && row.ListenerId is { } listener)
            {
                AddListener(directionListeners, key, listener);
                AddListener(endpointListeners, resolved.From, listener);
                AddListener(endpointListeners, target, listener);
            }
        }
        // A route is a graph of merged directed links, while link decline separates
        // evidence kinds. Only a direction that the current prerequisite check has
        // confirmed as lost supports a change; a stale or coverage-unknown finding
        // never does.
        var lostDirections = baselineCovered
            ? await database
                .LinkDeclineFindings.AsNoTracking()
                .Where(finding =>
                    finding.Open == true
                    && finding.Lost
                    && !finding.CoverageUnknown
                    && finding.CheckedAt == now
                    && finding.MinimumHopPrefixBytes == hops.MinimumBytes
                )
                .Select(finding => new LostDirection(finding.FromNodeId, finding.ToNodeId))
                .ToArrayAsync(cancellationToken)
            : [];
        var confirmed = lostDirections.Select(lost => (lost.From, lost.To)).ToHashSet();
        // A propagation event makes its member links temporary only for the hours
        // recorded on the member, including an ended event. The same direction
        // observed persistently outside that period stays ordinary evidence.
        // Only the earlier baseline loses hours; current evidence is never removed.
        var propagation = baselineCovered
            ? await (
                from member in evidence.PropagationMembers.AsNoTracking()
                join finding in evidence.DistantLinkFindings.AsNoTracking()
                    on member.FindingId equals finding.Id
                where finding.MinimumHopPrefixBytes == hops.MinimumBytes
                select new PropagationWindow(
                    finding.FromNodeId,
                    finding.ToNodeId,
                    member.FirstObserved,
                    member.LastObserved
                )
            ).ToArrayAsync(cancellationToken)
            : [];
        foreach (var window in propagation)
        {
            if (!edges.TryGetValue(new(window.From, window.To), out var accumulator))
            {
                continue;
            }
            var first = HistoryRetention.Hour(window.FirstObserved);
            var last = HistoryRetention.Hour(window.LastObserved);
            for (var index = 0; index < baselineEnd; index++)
            {
                if (covered[index] >= first && covered[index] <= last)
                {
                    accumulator.Exclude(index);
                }
            }
        }
        foreach (var accumulator in edges.Values)
        {
            accumulator.RecountBaselineDays(baselineEnd, dayOfHour);
        }
        var nodeIds = edges.Keys.SelectMany(key => new[] { key.From, key.To }).Distinct().ToArray();
        var repeaters = (
            await evidence
                .MeshNodes.AsNoTracking()
                .Where(node => nodeIds.Contains(node.Id) && node.Role == NodeRole.Repeater)
                .Select(node => node.Id)
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
        var baselineForwarding = baselineCovered
            ? await ForwardingAsync(evidence, baselineStarts, restricted, cancellationToken)
            : [];
        var recentForwarding = await ForwardingAsync(
            evidence,
            recentStarts,
            restricted,
            cancellationToken
        );
        var baselineEdges = new HashSet<(Guid From, Guid To)>();
        var recentEdges = new HashSet<(Guid From, Guid To)>();
        foreach (var (key, accumulator) in edges)
        {
            var edge = (key.From, key.To);
            if (baselineCovered && accumulator.Persistent(baselineEnd))
            {
                baselineEdges.Add(edge);
            }
            if (accumulator.Active(baselineEnd, covered.Count) > 0)
            {
                recentEdges.Add(edge);
            }
        }
        var baselineGraph = new DirectedGraph(
            [.. baselineEdges],
            [.. ActiveRepeaters(repeaters, baselineEdges, baselineForwarding)]
        );
        var recentGraph = new DirectedGraph(
            [.. recentEdges],
            [.. ActiveRepeaters(repeaters, recentEdges, recentForwarding)]
        );
        var recentRepeaters = recentGraph.Repeaters;
        var baselineReader = baselineGraph.Reader();
        var recentReader = recentGraph.Reader();
        var observerHours = await ObserverHoursAsync(
            evidence,
            covered,
            recentFrom,
            cancellationToken
        );
        var activity = await ActivityAsync(
            evidence,
            nodeIds,
            recentStarts,
            listeners,
            cancellationToken
        );
        var openByPair = openFindings.ToDictionary(finding => new EdgeKey(
            finding.FromNodeId,
            finding.ToNodeId
        ));
        var openByDestination = openFindings.ToLookup(finding => finding.ToNodeId);
        IEnumerable<Guid> candidates = openFindings.Select(finding => finding.ToNodeId);
        if (baselineCovered)
        {
            candidates = candidates.Concat(baselineReader.Nodes);
        }
        var destinations = candidates.Distinct().Order().ToArray();
        foreach (var destination in destinations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentRoutes = recentReader
                .RoutesTo(destination, cancellationToken)
                .ToDictionary(route => route.From);
            if (baselineCovered)
            {
                foreach (var previous in baselineReader.RoutesTo(destination, cancellationToken))
                {
                    if (previous.From == destination)
                    {
                        continue;
                    }
                    // Endpoints may be non-repeaters; only intermediate transit is
                    // restricted by DirectedGraph.
                    currentRoutes.TryGetValue(previous.From, out var current);
                    var key = new EdgeKey(previous.From, destination);
                    if (openByPair.ContainsKey(key))
                    {
                        continue;
                    }
                    if (
                        current is not null
                        && current.Hops <= previous.Hops
                        && current.Alternatives >= previous.Alternatives
                    )
                    {
                        continue;
                    }
                    var finding = Evaluate(
                        key,
                        previous,
                        current,
                        baselineReader,
                        recentRepeaters,
                        recentEdges,
                        restricted,
                        directionListeners,
                        endpointListeners,
                        observerHours,
                        activity,
                        confirmed,
                        now,
                        recentFrom,
                        end,
                        baselineFrom,
                        baselineStarts.Length,
                        recentStarts.Length,
                        cancellationToken
                    );
                    if (finding is not null)
                    {
                        database.RouteChangeFindings.Add(finding);
                    }
                }
            }
            foreach (var finding in openByDestination[destination])
            {
                currentRoutes.TryGetValue(finding.FromNodeId, out var current);
                var relevant = RelevantObservers(
                    finding.FromNodeId,
                    finding.ToNodeId,
                    [],
                    directionListeners,
                    endpointListeners
                );
                var observersRecent = ObserverCovered(relevant, observerHours, false);
                if (finding.BridgeNodeId is { } bridge)
                {
                    observersRecent &= ObserverCovered(
                        EndpointObservers(bridge, endpointListeners),
                        observerHours,
                        false
                    );
                }
                Refresh(
                    finding,
                    current,
                    now,
                    recentFrom,
                    end,
                    recentStarts.Length,
                    observersRecent,
                    activity.Contains(finding.FromNodeId) && activity.Contains(finding.ToNodeId)
                );
            }
        }
        await database.SaveChangesAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private RouteChangeFinding? Evaluate(
        EdgeKey key,
        Route previous,
        Route? current,
        DirectedGraph.RouteReader baseline,
        IReadOnlySet<Guid> recentRepeaters,
        IReadOnlySet<(Guid From, Guid To)> recentEdges,
        IReadOnlySet<Guid> restricted,
        Dictionary<EdgeKey, HashSet<Guid>> directionListeners,
        Dictionary<Guid, HashSet<Guid>> endpointListeners,
        Dictionary<Guid, ObserverHours> observerHours,
        HashSet<Guid> activity,
        HashSet<(Guid From, Guid To)> confirmed,
        Instant now,
        Instant from,
        Instant to,
        Instant baselineFrom,
        int baselineCoveredHours,
        int recentCoveredHours,
        CancellationToken cancellationToken
    )
    {
        // RoutesTo has just built the destination's search tree on this reader, so
        // the primary path is read from it rather than searched again for the pair.
        var previousPath = baseline
            .PathFromLastSearch(key.From)
            .GetOrElse(ImmutableArray<Guid>.Empty);
        if (previousPath.IsDefaultOrEmpty)
        {
            return null;
        }
        var affected = new HashSet<EdgeKey>();
        AddPathEdges(affected, previousPath);
        var lostFirstHops = previous
            .FirstHops.Where(hop => current is null || !current.FirstHops.Contains(hop))
            .Order()
            .ToArray();
        // The bridge is the intermediate where the earlier route stops working. It
        // may be a repeater that is genuinely gone, or a still active first hop whose
        // onward link disappeared. Only the genuinely missing case stands in for a
        // link-decline confirmation.
        var attribution = RouteBreak(previousPath, recentEdges, recentRepeaters, restricted);
        foreach (var hop in lostFirstHops)
        {
            affected.Add(new(key.From, hop));
            // The canonical path from a lost first hop can return through the
            // source. Keep the explanation on a route that starts with source -> hop
            // and never uses the source again.
            var path = baseline
                .PathAvoiding(hop, key.To, key.From, cancellationToken)
                .GetOrElse(ImmutableArray<Guid>.Empty);
            if (path.IsDefaultOrEmpty)
            {
                continue;
            }
            AddPathEdges(affected, path);
            if (!attribution.Missing)
            {
                var full = ImmutableArray.CreateBuilder<Guid>(path.Length + 1);
                full.Add(key.From);
                full.AddRange(path);
                var branch = RouteBreak(
                    full.ToImmutable(),
                    recentEdges,
                    recentRepeaters,
                    restricted
                );
                if (branch.Missing || attribution.Bridge is null)
                {
                    attribution = branch;
                }
            }
        }
        var relevant = RelevantObservers(
            key.From,
            key.To,
            affected,
            directionListeners,
            endpointListeners
        );
        // An unrelated listener never proves that this pair was observable.
        if (!ObserverCovered(relevant, observerHours, true))
        {
            return null;
        }
        // The bridge must have its own listener evidence. A surviving listener at
        // one endpoint cannot mask the loss of the listener that observed the
        // intermediate repeater.
        if (
            attribution.Bridge is { } bridge
            && !ObserverCovered(
                BridgeObservers(bridge, affected, directionListeners, endpointListeners),
                observerHours,
                true
            )
        )
        {
            return null;
        }
        // Both route ends must still be carrying traffic. The missing bridge is
        // derived from the previous route and is allowed to be quiet.
        if (!activity.Contains(key.From) || !activity.Contains(key.To))
        {
            return null;
        }
        // A change caused only by a link that is not confirmed lost and has no
        // genuinely missing bridge is not evidence of a route change. An active
        // breakpoint is attribution, not confirmation.
        if (!attribution.Missing && !affected.Any(edge => confirmed.Contains((edge.From, edge.To))))
        {
            return null;
        }
        return new()
        {
            Id = GuidV7.Create(clock),
            FromNodeId = key.From,
            ToNodeId = key.To,
            BridgeNodeId = attribution.Bridge,
            Open = true,
            DetectedAt = now,
            CheckedAt = now,
            From = from,
            To = to,
            BaselineFrom = baselineFrom,
            BaselineTo = from,
            CoverageUnknown = false,
            BaselineCoveredHours = baselineCoveredHours,
            RecentCoveredHours = recentCoveredHours,
            MinimumHopPrefixBytes = hops.MinimumBytes,
            PreviousHops = previous.Hops,
            PreviousAlternatives = previous.Alternatives,
            CurrentHops = current?.Hops,
            CurrentAlternatives = current?.Alternatives ?? 0,
        };
    }

    private static void AddPathEdges(HashSet<EdgeKey> edges, ImmutableArray<Guid> path)
    {
        for (var index = 0; index + 1 < path.Length; index++)
        {
            edges.Add(new(path[index], path[index + 1]));
        }
    }

    private record Break(Guid? Bridge, bool Missing);

    private static Break RouteBreak(
        ImmutableArray<Guid> path,
        IReadOnlySet<(Guid From, Guid To)> recentEdges,
        IReadOnlySet<Guid> recentRepeaters,
        IReadOnlySet<Guid> restricted
    )
    {
        // A missing downstream repeater also removes its incoming edge. Prefer
        // that repeater over an active predecessor with a missing onward link.
        Guid? breakpoint = null;
        for (var index = 1; index + 1 < path.Length; index++)
        {
            var node = path[index];
            if (restricted.Contains(node))
            {
                continue;
            }
            if (!recentRepeaters.Contains(node))
            {
                return new(node, true);
            }
            if (
                !recentEdges.Contains((path[index - 1], node))
                || !recentEdges.Contains((node, path[index + 1]))
            )
            {
                breakpoint ??= node;
            }
        }
        return new(breakpoint, false);
    }

    private static HashSet<Guid> RelevantObservers(
        Guid from,
        Guid to,
        HashSet<EdgeKey> edges,
        Dictionary<EdgeKey, HashSet<Guid>> directionListeners,
        Dictionary<Guid, HashSet<Guid>> endpointListeners
    )
    {
        var relevant = new HashSet<Guid>();
        foreach (var edge in edges)
        {
            if (directionListeners.TryGetValue(edge, out var found))
            {
                relevant.UnionWith(found);
            }
        }
        if (endpointListeners.TryGetValue(from, out var fromListeners))
        {
            relevant.UnionWith(fromListeners);
        }
        if (endpointListeners.TryGetValue(to, out var toListeners))
        {
            relevant.UnionWith(toListeners);
        }
        return relevant;
    }

    private static HashSet<Guid> BridgeObservers(
        Guid bridge,
        HashSet<EdgeKey> edges,
        Dictionary<EdgeKey, HashSet<Guid>> directionListeners,
        Dictionary<Guid, HashSet<Guid>> endpointListeners
    )
    {
        var relevant = EndpointObservers(bridge, endpointListeners);
        foreach (var edge in edges)
        {
            if (
                (edge.From == bridge || edge.To == bridge)
                && directionListeners.TryGetValue(edge, out var found)
            )
            {
                relevant.UnionWith(found);
            }
        }
        return relevant;
    }

    private static HashSet<Guid> EndpointObservers(
        Guid node,
        Dictionary<Guid, HashSet<Guid>> endpointListeners
    ) => endpointListeners.TryGetValue(node, out var listeners) ? [.. listeners] : [];

    private static bool ObserverCovered(
        HashSet<Guid> relevant,
        Dictionary<Guid, ObserverHours> hours,
        bool both
    )
    {
        foreach (var observer in relevant)
        {
            if (
                hours.TryGetValue(observer, out var found)
                && found.Recent >= MinimumRecentCoveredHours
                && (!both || found.Baseline >= MinimumBaselineCoveredHours)
            )
            {
                return true;
            }
        }
        return false;
    }

    private static void Refresh(
        RouteChangeFinding finding,
        Route? current,
        Instant now,
        Instant from,
        Instant to,
        int recentCoveredHours,
        bool observersRecent,
        bool activeBoth
    )
    {
        // A delayed check must not move the record backwards.
        if (now < finding.CheckedAt)
        {
            return;
        }
        finding.CheckedAt = now;
        // Recovery needs positive evidence from the current day, not silence. The
        // original baseline and the last confirmed change stay attached to the
        // occurrence even when a later check is unknown or healthy again.
        if (!observersRecent || !activeBoth)
        {
            finding.CoverageUnknown = true;
            return;
        }
        finding.CoverageUnknown = false;
        if (
            current is { } route
            && route.Hops <= finding.PreviousHops
            && route.Alternatives >= finding.PreviousAlternatives
        )
        {
            finding.Open = null;
            finding.RecoveredAt = now;
            return;
        }
        // The observed period and its coverage advance only together with the
        // confirmed metrics they describe.
        finding.From = from;
        finding.To = to;
        finding.RecentCoveredHours = recentCoveredHours;
        finding.CurrentHops = current?.Hops;
        finding.CurrentAlternatives = current?.Alternatives ?? 0;
    }

    private static async Task<HashSet<Guid>> ForwardingAsync(
        TrackingDbContext database,
        Instant[] starts,
        HashSet<Guid> restricted,
        CancellationToken cancellationToken
    )
    {
        if (starts.Length == 0)
        {
            return [];
        }
        return (
            await database
                .RelayTrafficHours.AsNoTracking()
                .Where(row => starts.Contains(row.Start) && !restricted.Contains(row.NodeId))
                .Select(row => row.NodeId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        ).ToHashSet();
    }

    private static HashSet<Guid> ActiveRepeaters(
        HashSet<Guid> repeaters,
        HashSet<(Guid From, Guid To)> edges,
        HashSet<Guid> forwarding
    )
    {
        var endpoints = edges.SelectMany(edge => new[] { edge.From, edge.To }).ToHashSet();
        return repeaters
            .Where(node => endpoints.Contains(node) || forwarding.Contains(node))
            .ToHashSet();
    }

    // Observer summaries are aggregated per observer in SQL. A completed global hour
    // alone cannot show that any listener was still feeding the summaries.
    private static async Task<Dictionary<Guid, ObserverHours>> ObserverHoursAsync(
        TrackingDbContext database,
        List<Instant> covered,
        Instant recentFrom,
        CancellationToken cancellationToken
    )
    {
        if (covered.Count == 0)
        {
            return [];
        }
        var starts = covered.ToArray();
        var rows = await database
            .ObserverTrafficHours.AsNoTracking()
            .Where(row => starts.Contains(row.Start))
            .GroupBy(row => row.ObserverId)
            .Select(group => new ObserverHours(
                group.Key,
                group.Count(row => row.Start >= recentFrom),
                group.Count(row => row.Start < recentFrom)
            ))
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(row => row.ObserverId);
    }

    private static async Task<HashSet<Guid>> ActivityAsync(
        TrackingDbContext database,
        Guid[] nodeIds,
        Instant[] recentStarts,
        Dictionary<Guid, Guid> listeners,
        CancellationToken cancellationToken
    )
    {
        var active = new HashSet<Guid>();
        if (nodeIds.Length == 0 || recentStarts.Length == 0)
        {
            return active;
        }
        active.UnionWith(
            await database
                .LinkTrafficHours.AsNoTracking()
                .Where(row => recentStarts.Contains(row.Start) && nodeIds.Contains(row.FromNodeId))
                .Select(row => row.FromNodeId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        active.UnionWith(
            await database
                .LinkTrafficHours.AsNoTracking()
                .Where(row =>
                    recentStarts.Contains(row.Start)
                    && row.ToNodeId != null
                    && nodeIds.Contains(row.ToNodeId.Value)
                )
                .Select(row => row.ToNodeId!.Value)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        active.UnionWith(
            await database
                .RelayTrafficHours.AsNoTracking()
                .Where(row =>
                    recentStarts.Contains(row.Start)
                    && nodeIds.Contains(row.NodeId)
                    && row.NonAdvertPayloads > 0
                )
                .Select(row => row.NodeId)
                .Distinct()
                .ToArrayAsync(cancellationToken)
        );
        // A listener endpoint proves its own activity through its observer summary.
        var observers = await database
            .ObserverTrafficHours.AsNoTracking()
            .Where(row => recentStarts.Contains(row.Start))
            .Select(row => row.ObserverId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        foreach (var observer in observers)
        {
            if (listeners.TryGetValue(observer, out var node) && nodeIds.Contains(node))
            {
                active.Add(node);
            }
        }
        return active;
    }

    private static void AddListener(
        Dictionary<EdgeKey, HashSet<Guid>> listeners,
        EdgeKey edge,
        Guid observer
    )
    {
        if (!listeners.TryGetValue(edge, out var found))
        {
            listeners[edge] = found = [];
        }
        found.Add(observer);
    }

    private static void AddListener(
        Dictionary<Guid, HashSet<Guid>> listeners,
        Guid node,
        Guid observer
    )
    {
        if (!listeners.TryGetValue(node, out var found))
        {
            listeners[node] = found = [];
        }
        found.Add(observer);
    }

    private record EdgeKey(Guid From, Guid To);

    private record GraphRow(
        Guid FromNodeId,
        Guid? ToNodeId,
        Guid? ListenerId,
        LinkEvidenceKind Evidence,
        byte[]? FirstHopPrefix,
        Instant Start,
        long Receptions
    );

    private record LostDirection(Guid From, Guid To);

    private record PropagationWindow(
        Guid From,
        Guid To,
        Instant FirstObserved,
        Instant LastObserved
    );

    private record ObserverHours(Guid ObserverId, int Recent, int Baseline);

    // One bit per covered hour keeps a direction's persistence compact regardless of
    // how many rows contributed to it. The day mask spans at most nine UTC dates.
    private class Accumulator(int words)
    {
        private readonly ulong[] hours = new ulong[words];
        private ulong baselineDays;

        public void Include(int index, long receptions, int day, bool baseline)
        {
            if (receptions <= 0)
            {
                return;
            }
            hours[index >> 6] |= 1UL << (index & 63);
            if (baseline)
            {
                baselineDays |= 1UL << day;
            }
        }

        public void Exclude(int index) => hours[index >> 6] &= ~(1UL << (index & 63));

        public int Active(int from, int to)
        {
            var count = 0;
            for (var index = from; index < to; index++)
            {
                if ((hours[index >> 6] & (1UL << (index & 63))) != 0)
                {
                    count++;
                }
            }
            return count;
        }

        public void RecountBaselineDays(int baselineEnd, int[] dayOfHour)
        {
            baselineDays = 0;
            for (var index = 0; index < baselineEnd; index++)
            {
                if ((hours[index >> 6] & (1UL << (index & 63))) != 0)
                {
                    baselineDays |= 1UL << dayOfHour[index];
                }
            }
        }

        public bool Persistent(int baselineEnd) =>
            Active(0, baselineEnd) >= MinimumBaselineActiveHours
            && BitOperations.PopCount(baselineDays) >= MinimumBaselineActiveDays;
    }
}
