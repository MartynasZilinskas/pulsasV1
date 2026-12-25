using System.Data;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Analytics;

// A repeater that appears twice in one resolved flood path is either forwarding its
// own transmission or the prefix catalogue named the same node at two positions.
// Only strong selections inside one uninterrupted run of resolved hops count: an
// unresolved or ambiguous hop can hide the identity on either side, so the chain is
// broken there instead of joining across it. A warning needs repeated distinct
// payloads, not repeated hearings of one transmission, and missing hours only make the
// current assessment uncertain; they never close an occurrence.
public class RoutingLoopManager(
    IDbContextFactory<TrackingDbContext> databases,
    IClock clock,
    HopPrefixPolicy hops
) : IRoutingLoopManager
{
    private static readonly Duration Width = Duration.FromHours(1);

    // The comparison window is the latest day of completed, evaluated hours.
    private static readonly Duration Window = Duration.FromHours(24);

    // Several examples of different payloads, not several observers hearing one.
    private const int MinimumDistinctPayloads = 3;
    private const long MinimumAffectedReceptions = 3;

    // The summaries keep at most three payload examples per hour.
    private const int ExampleLimit = 3;

    public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var end = HistoryRetention.Hour(now);
        var from = end - Window;
        // Delivery and maintenance create one context per unit of work. This check is
        // one unit and must not share change tracking with either.
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        await IdentityGate.CoordinateObserverReportsAsync(database, cancellationToken);
        // Evidence comes from one repeatable snapshot taken after the gates, so the
        // loop numerator and the relay denominator describe the same compacted hours
        // even while an hour is being recomputed. A later commit is seen next time.
        await using var evidence = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await evidence.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        // Only open occurrences under the active prefix policy are ours. A finding for
        // another policy keeps its own evidence and is never closed from this run.
        var open = await database
            .RoutingLoopFindings.Where(finding =>
                finding.Open == true && finding.MinimumHopPrefixBytes == hops.MinimumBytes
            )
            .ToDictionaryAsync(finding => finding.NodeId, cancellationToken);
        var read = await ReadAsync(evidence, from, end, open, cancellationToken);
        Evaluate(database, read, open, from, end, now, cancellationToken);
        await database.SaveChangesAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // The hour is already compacted, so this only reads its projections and writes
    // the loop summaries. Each row is one repeater for one hour.
    internal static async Task SummarizeAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> floods,
        Instant start,
        int minimum,
        CancellationToken cancellationToken
    )
    {
        // The same flood histories and the same prefix width as the relay denominator:
        // a hop credited here must also be credited to the repeater traffic share.
        var rows =
            from reception in floods
            where reception.Packet!.PathPrefixWidth >= minimum
            join hop in ResolvedHopManager.Unrestricted(db) on reception.Id equals hop.ReceptionId
            orderby hop.ReceptionId, hop.Position
            select new HopRow(
                hop.ReceptionId,
                hop.Position,
                hop.NodeId,
                reception.Packet!.ContentId
            );
        var loops = new Dictionary<Guid, Accumulator>();
        Guid? receptionId = null;
        Guid contentId = default;
        var lastPosition = -1;
        HashSet<Guid>? seen = null;
        HashSet<Guid>? repeated = null;
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (receptionId != row.ReceptionId)
            {
                if (receptionId is { } previous)
                {
                    Flush(loops, repeated!, previous, contentId);
                }
                receptionId = row.ReceptionId;
                contentId = row.ContentId;
                lastPosition = -1;
                seen = [];
                repeated = [];
            }
            // A missing position is an unresolved or ambiguous hop. The two sides
            // cannot be proven to be the same forwarding chain.
            if (row.Position != lastPosition + 1)
            {
                seen!.Clear();
            }
            if (!seen!.Add(row.NodeId))
            {
                repeated!.Add(row.NodeId);
            }
            lastPosition = row.Position;
        }
        if (receptionId is { } last)
        {
            Flush(loops, repeated!, last, contentId);
        }
        if (loops.Count == 0)
        {
            return;
        }
        // The caller replaces a rebuilt hour and has already removed its old rows;
        // a legacy backfill runs only when the hour carries no loop summary yet.
        db.RoutingLoopHours.AddRange(
            loops.Select(pair => new RoutingLoopHour
            {
                Start = start,
                NodeId = pair.Key,
                AffectedReceptions = pair.Value.AffectedReceptions,
                PayloadIds = [.. pair.Value.Payloads],
                ExampleIds = [.. pair.Value.Examples],
            })
        );
    }

    // A reception can repeat the same node several times, but it is one affected
    // reception for that repeater. Payload examples stay paired with the reception
    // that represents them so a reader can show the path behind each one.
    private static void Flush(
        Dictionary<Guid, Accumulator> loops,
        HashSet<Guid> repeated,
        Guid receptionId,
        Guid contentId
    )
    {
        foreach (var nodeId in repeated)
        {
            if (!loops.TryGetValue(nodeId, out var loop))
            {
                loops[nodeId] = loop = new();
            }
            loop.AffectedReceptions++;
            if (loop.Payloads.Count < ExampleLimit && !loop.Payloads.Contains(contentId))
            {
                loop.Payloads.Add(contentId);
                loop.Examples.Add(receptionId);
            }
        }
    }

    private async Task<Evidence> ReadAsync(
        TrackingDbContext database,
        Instant from,
        Instant end,
        IReadOnlyDictionary<Guid, RoutingLoopFinding> open,
        CancellationToken cancellationToken
    )
    {
        // Empty hours never create a TrafficHour, so only populated hours are expected.
        // A late reception still waiting for compaction makes its hour expected but not
        // readable, exactly as PendingAsync would schedule it.
        var summarised = await database
            .TrafficHours.AsNoTracking()
            .Where(hour => hour.Start >= from && hour.Start < end)
            .Select(hour => hour.Start)
            .ToArrayAsync(cancellationToken);
        var pending = await database
            .MeshPacketReceptions.AsNoTracking()
            .Where(reception =>
                !reception.TrafficCompacted
                && reception.ArrivedAt >= from
                && reception.ArrivedAt < end
            )
            .Select(reception =>
                ArrivalBuckets.Bin(Width, reception.ArrivedAt, NodaConstants.UnixEpoch)
            )
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var expected = summarised.Concat(pending).ToHashSet();
        // An hour is readable only when every reception has been compacted, the hour
        // carries summaries under this prefix policy, and its detail was not pruned.
        var evaluated = await TrafficCoverage
            .Complete(database)
            .Where(hour =>
                hour.Start >= from
                && hour.Start < end
                && hour.MinimumHopPrefixBytes == hops.MinimumBytes
                && hour.LoopsCompletedAt != null
                && !database.TrafficPruningHours.Any(pruned => pruned.Start == hour.Start)
            )
            .Select(hour => hour.Start)
            .ToArrayAsync(cancellationToken);
        var starts = evaluated.ToHashSet();
        // A sparse window with nothing populated has no evidence to close anything; a
        // pruned hour or one still awaiting compaction is missing coverage.
        var covered =
            expected.Count > 0
            && expected.SetEquals(starts)
            && !await database.TrafficPruningHours.AnyAsync(
                pruned => pruned.Start >= from && pruned.Start < end,
                cancellationToken
            );
        var rows =
            starts.Count == 0
                ? []
                : await database
                    .RoutingLoopHours.AsNoTracking()
                    .Where(row => starts.Contains(row.Start))
                    .Select(row => new Summary(
                        row.NodeId,
                        row.AffectedReceptions,
                        row.PayloadIds,
                        row.ExampleIds
                    ))
                    .ToArrayAsync(cancellationToken);
        var loops = new Dictionary<Guid, Aggregate>();
        foreach (var row in rows)
        {
            if (!loops.TryGetValue(row.NodeId, out var loop))
            {
                loops[row.NodeId] = loop = new();
            }
            loop.AffectedReceptions += row.AffectedReceptions;
            // Hour summaries are capped at three payloads each. The union is capped
            // for the same reason: a finding only needs to establish three.
            for (var index = 0; index < row.PayloadIds.Length; index++)
            {
                var payloadId = row.PayloadIds[index];
                if (loop.Payloads.Count >= ExampleLimit || loop.Payloads.Contains(payloadId))
                {
                    continue;
                }
                loop.Payloads.Add(payloadId);
                if (index < row.ExampleIds.Length)
                {
                    loop.Examples.Add(row.ExampleIds[index]);
                }
            }
        }
        // Open occurrences are included even when this window shows no loop, so the
        // denominator is still read before a recovery closes the occurrence.
        var nodeIds = loops.Keys.Union(open.Keys).Distinct().ToArray();
        // The relay row for the same node is the denominator: how many distinct
        // receptions credited this repeater at all in the readable hours.
        var eligible =
            nodeIds.Length == 0
                ? new Dictionary<Guid, long>()
                : (
                    await database
                        .RelayTrafficHours.AsNoTracking()
                        .Where(row => starts.Contains(row.Start) && nodeIds.Contains(row.NodeId))
                        .GroupBy(row => row.NodeId)
                        .Select(group => new Eligible(group.Key, group.Sum(row => row.Receptions)))
                        .ToArrayAsync(cancellationToken)
                ).ToDictionary(row => row.NodeId, row => row.Receptions);
        // Only a signed repeater role is an eligible subject. A node that became an
        // observer or was moderated after its paths were summarised is excluded too.
        var allowed =
            nodeIds.Length == 0
                ? new HashSet<Guid>()
                : (
                    await database
                        .MeshNodes.AsNoTracking()
                        .Where(node =>
                            nodeIds.Contains(node.Id)
                            && node.Role == NodeRole.Repeater
                            && !database.Observers.Any(observer =>
                                observer.PublicKey == node.PublicKey
                            )
                            && !database.IdentityPolicies.Any(policy =>
                                policy.PublicKey == node.PublicKey
                            )
                        )
                        .Select(node => node.Id)
                        .ToArrayAsync(cancellationToken)
                ).ToHashSet();
        var corrected = await ReEvaluatedExamplesAsync(
            database,
            open,
            starts,
            from,
            end,
            cancellationToken
        );
        return new Evidence(covered, loops, eligible, allowed, corrected);
    }

    // An open occurrence is corrected only from summaries. When every reception that
    // produced its examples still lies inside the readable window and its hour was
    // re-evaluated, the refreshed hour summaries already reflect the corrected
    // selections. Examples that aged out of the window are not evidence: recovery then
    // needs traffic credited to the node inside the current window instead.
    private static async Task<HashSet<Guid>> ReEvaluatedExamplesAsync(
        TrackingDbContext database,
        IReadOnlyDictionary<Guid, RoutingLoopFinding> open,
        HashSet<Instant> evaluated,
        Instant from,
        Instant end,
        CancellationToken cancellationToken
    )
    {
        var subjects = open.Where(pair => pair.Value.ExampleIds.Length > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ExampleIds);
        var ids = subjects.Values.SelectMany(example => example).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }
        var arrivalById = await database
            .MeshPacketReceptions.AsNoTracking()
            .Where(reception => ids.Contains(reception.Id))
            .Select(reception => new { reception.Id, reception.ArrivedAt })
            .ToDictionaryAsync(row => row.Id, row => row.ArrivedAt, cancellationToken);
        var reEvaluated = new HashSet<Guid>();
        foreach (var (nodeId, examples) in subjects)
        {
            if (
                examples.All(example =>
                    arrivalById.TryGetValue(example, out var at)
                    && at >= from
                    && at < end
                    && evaluated.Contains(HistoryRetention.Hour(at))
                )
            )
            {
                reEvaluated.Add(nodeId);
            }
        }
        return reEvaluated;
    }

    private void Evaluate(
        TrackingDbContext database,
        Evidence evidence,
        Dictionary<Guid, RoutingLoopFinding> open,
        Instant from,
        Instant end,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        // Missing populated hours are uncertainty, not proof that the loops went away.
        var covered = evidence.Covered;
        foreach (var nodeId in evidence.Loops.Keys.Union(open.Keys).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finding = open.GetValueOrDefault(nodeId);
            if (finding?.CheckedAt > now)
            {
                continue;
            }
            var loop = evidence.Loops.GetValueOrDefault(nodeId);
            var affected = loop?.AffectedReceptions ?? 0;
            var distinct = loop?.Payloads.Count ?? 0;
            var qualified =
                loop is not null
                && evidence.Allowed.Contains(nodeId)
                && distinct >= MinimumDistinctPayloads
                && affected >= MinimumAffectedReceptions;
            if (finding is null)
            {
                if (!qualified)
                {
                    continue;
                }
                database.RoutingLoopFindings.Add(
                    new RoutingLoopFinding
                    {
                        Id = GuidV7.Create(clock),
                        NodeId = nodeId,
                        Open = true,
                        DetectedAt = now,
                        CheckedAt = now,
                        From = from,
                        To = end,
                        AffectedReceptions = affected,
                        EligibleReceptions = evidence.Eligible.GetValueOrDefault(nodeId),
                        DistinctPayloads = distinct,
                        MinimumHopPrefixBytes = hops.MinimumBytes,
                        CoverageUnknown = !covered,
                        ExampleIds = [.. loop!.Examples],
                    }
                );
                continue;
            }
            // The same occurrence is refreshed in place; a repeated check must not
            // open another one for the same node and policy.
            if (qualified)
            {
                finding.CheckedAt = now;
                finding.From = from;
                finding.To = end;
                finding.AffectedReceptions = affected;
                finding.EligibleReceptions = evidence.Eligible.GetValueOrDefault(nodeId);
                finding.DistinctPayloads = distinct;
                finding.CoverageUnknown = !covered;
                finding.ExampleIds = [.. loop!.Examples];
                continue;
            }
            // Elapsed time alone never closes an occurrence. Recovery needs a readable
            // window plus either traffic credited to the node inside it or examples
            // whose hours were re-evaluated here rather than aged out.
            var affirmative =
                evidence.Eligible.GetValueOrDefault(nodeId) > 0
                || evidence.ReEvaluatedExamples.Contains(nodeId);
            if (covered && affirmative)
            {
                // The confirmed period, counts and examples stay for history; the
                // reader revalidates any sample that no longer exists.
                finding.Open = null;
                finding.CheckedAt = now;
                finding.RecoveredAt = now;
                finding.CoverageUnknown = false;
                continue;
            }
            // No coverage or no affirmative evidence: keep the last confirmed values.
            // Coverage itself is still known when every populated hour was read.
            finding.CheckedAt = now;
            finding.CoverageUnknown = !covered;
        }
    }

    private class Accumulator
    {
        public long AffectedReceptions { get; set; }
        public List<Guid> Payloads { get; } = [];
        public List<Guid> Examples { get; } = [];
    }

    private class Aggregate
    {
        public long AffectedReceptions { get; set; }
        public List<Guid> Payloads { get; } = [];
        public List<Guid> Examples { get; } = [];
    }

    private record Evidence(
        bool Covered,
        Dictionary<Guid, Aggregate> Loops,
        Dictionary<Guid, long> Eligible,
        HashSet<Guid> Allowed,
        HashSet<Guid> ReEvaluatedExamples
    );

    private record HopRow(Guid ReceptionId, int Position, Guid NodeId, Guid ContentId);

    private record Summary(
        Guid NodeId,
        long AffectedReceptions,
        Guid[] PayloadIds,
        Guid[] ExampleIds
    );

    private record Eligible(Guid NodeId, long Receptions);
}
