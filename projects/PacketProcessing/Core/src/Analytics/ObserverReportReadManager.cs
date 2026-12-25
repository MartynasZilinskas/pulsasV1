using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Analytics.IObserverReportReadManager;

namespace Pulsas.PacketProcessing.Core.Analytics;

public class ObserverReportReadManager(
    IDbContextFactory<TrackingDbContext> databases,
    HopPrefixPolicy policy
) : IObserverReportReadManager
{
    private class Entry<T>
    {
        public required Guid Id { get; init; }
        public required Instant Time { get; init; }
        public required bool Recovered { get; init; }
        public required T Finding { get; init; }
        public string? Name { get; init; }
        public string? ToName { get; init; }
        public string? BridgeName { get; init; }
    }

    private static Task<Entry<T>[]> ReadPageAsync<T>(
        IQueryable<Entry<T>> visible,
        Page input,
        CancellationToken cancellationToken
    )
        where T : class
    {
        var query = input.After.Match(
            none: () => visible,
            some: after =>
                visible.Where(row =>
                    (!after.Recovered && row.Recovered)
                    || (
                        row.Recovered == after.Recovered
                        && (
                            row.Time < after.Time
                            || (row.Time == after.Time && row.Id.CompareTo(after.Id) < 0)
                        )
                    )
                )
        );
        return query
            .AsNoTracking()
            .OrderBy(row => row.Recovered)
            .ThenByDescending(row => row.Time)
            .ThenByDescending(row => row.Id)
            .Take(input.Limit)
            .ToArrayAsync(cancellationToken);
    }

    private static IPathEvidenceManager.Evidence LinkEvidence(LinkEvidenceKind kind) =>
        kind switch
        {
            LinkEvidenceKind.DirectAdvert => IPathEvidenceManager.Evidence.DirectAdvert,
            LinkEvidenceKind.AdvertFirstHop => IPathEvidenceManager.Evidence.AdvertFirstHop,
            LinkEvidenceKind.ConsecutiveHops => IPathEvidenceManager.Evidence.ConsecutiveHops,
            _ => throw new InvalidOperationException("Unknown stored link evidence."),
        };

    public async Task<ImmutableArray<ResolutionFinding>> ReadResolutionDeclinesAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.ResolutionDeclineFindings
            where f.RecoveredAt != null || f.MinimumHopPrefixBytes == policy.MinimumBytes
            select new Entry<ResolutionDeclineFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        static IPathEvidenceManager.WidthQuality Counts(int width, ResolutionCounts c) =>
            new(
                width,
                c.Resolved,
                c.Ambiguous,
                c.Unresolved,
                c.Unknown,
                c.Pending,
                c.Excluded,
                c.Unsupported,
                c.Rejected
            );
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new ResolutionFinding(
                    f.Id,
                    f.RegionCode,
                    f.PrefixBytes,
                    f.MinimumHopPrefixBytes,
                    f.BaselineDays,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.BaselineFrom,
                    f.BaselineTo,
                    f.CoverageUnknown,
                    Counts(f.PrefixBytes, f.Current),
                    Counts(f.PrefixBytes, f.Baseline),
                    [.. f.Prefixes],
                    [.. f.NewCollisions]
                );
            }),
        ];
    }

    public async Task<ImmutableArray<LoopFinding>> ReadRoutingLoopsAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var visible =
            from f in db.RoutingLoopFindings
            join n in db.MeshNodes on f.NodeId equals n.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey)
            where
                f.RecoveredAt != null
                || (
                    f.MinimumHopPrefixBytes == policy.MinimumBytes
                    && n.Role == NodeRole.Repeater
                    && !db.Observers.Any(o => o.PublicKey == n.PublicKey)
                )
            select new Entry<RoutingLoopFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = n.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        if (rows.Length == 0)
        {
            return [];
        }
        var ids = rows.SelectMany(r => r.Finding.ExampleIds).Distinct().ToArray();
        var hops = await (
            from r in ReceptionPredicates.FloodHistory(db.EligibleReceptions)
            where ids.Contains(r.Id) && r.Packet!.PathPrefixWidth >= policy.MinimumBytes
            join h in ResolvedHopManager.Unrestricted(db) on r.Id equals h.ReceptionId
            join n in db.MeshNodes on h.NodeId equals n.Id
            orderby r.Id, h.Position
            select new
            {
                r.Id,
                r.ArrivedAt,
                h.Position,
                h.NodeId,
                n.Name,
            }
        ).ToArrayAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        var paths = hops.ToLookup(h => h.Id);
        // Never stitch together the two sides of a corrected or hidden hop.
        IEnumerable<LoopExample> Examples(RoutingLoopFinding finding)
        {
            foreach (var id in finding.ExampleIds)
            {
                var segment = ImmutableArray.CreateBuilder<LoopHop>();
                var expected = -1;
                foreach (var hop in paths[id])
                {
                    if (hop.Position != expected)
                    {
                        segment.Clear();
                    }
                    expected = hop.Position + 1;
                    if (segment.Count == 0 && hop.NodeId != finding.NodeId)
                    {
                        continue;
                    }
                    segment.Add(new(hop.NodeId, hop.Name));
                    if (segment.Count > 1 && hop.NodeId == finding.NodeId)
                    {
                        yield return new(hop.ArrivedAt, segment.ToImmutable());
                        break;
                    }
                }
            }
        }
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                var examples = Examples(f).ToImmutableArray();
                return new LoopFinding(
                    f.Id,
                    f.NodeId,
                    row.Name,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.AffectedReceptions,
                    f.EligibleReceptions,
                    f.DistinctPayloads,
                    f.MinimumHopPrefixBytes,
                    f.CoverageUnknown || (f.Open == true && examples.Length < f.DistinctPayloads),
                    examples
                );
            }),
        ];
    }

    public async Task<ImmutableArray<NightFinding>> ReadNightGapsAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var visible =
            from f in db.NightGapFindings
            join n in db.MeshNodes on f.NodeId equals n.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey)
            where
                f.RecoveredAt != null
                || (
                    f.MinimumHopPrefixBytes == policy.MinimumBytes
                    && n.Role == NodeRole.Repeater
                    && n.AdvertMetadataTimestamp != null
                    && !db.Observers.Any(o => o.PublicKey == n.PublicKey)
                )
            select new Entry<NightGapFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = n.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        if (rows.Length == 0)
        {
            return [];
        }
        // Read only device-supplied metrics for the displayed nights. Resolve
        // these at read time so corrections and reporter restrictions still apply.
        var ids = rows.Select(r => r.Finding.NodeId).Distinct().ToArray();
        var starts = rows.SelectMany(r => r.Finding.Periods)
            .SelectMany(NightHours)
            .Distinct()
            .ToArray();
        var samples = await db
            .EligibleTelemetryHours.Where(h =>
                ids.Contains(h.NodeId)
                && starts.Contains(h.Start)
                && (
                    h.Metric == DeviceMetric.BatteryVoltage
                    || h.Metric == DeviceMetric.SupplyVoltage
                    || h.Metric == DeviceMetric.Uptime
                )
            )
            .Select(h => new
            {
                h.NodeId,
                h.Start,
                h.Metric,
                h.Last,
                h.LastAt,
                h.LastResetAt,
            })
            .ToArrayAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        var byHour = samples.ToLookup(h => (h.NodeId, h.Start));
        NightPeriod Period(Guid nodeId, NightGapPeriod period)
        {
            var data = NightHours(period)
                .SelectMany(hour => byHour[(nodeId, hour)])
                .OrderByDescending(h => h.LastAt)
                .ToArray();
            double? Voltage(DeviceMetric metric) =>
                data.Where(h => h.Metric == metric).Select(h => (double?)h.Last).FirstOrDefault();
            return new(
                period.Sunset,
                period.Sunrise,
                period.SilentFrom,
                period.ReturnedAt,
                period.ForwardingHours,
                period.AdvertHours,
                period.ReportingObservers,
                Voltage(DeviceMetric.BatteryVoltage),
                Voltage(DeviceMetric.SupplyVoltage),
                data.Where(h => h.Metric == DeviceMetric.Uptime).Max(h => h.LastResetAt)
            );
        }
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new NightFinding(
                    f.Id,
                    f.NodeId,
                    row.Name,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.AffectedNights,
                    f.CoveredNights,
                    f.MinimumHopPrefixBytes,
                    f.CoverageUnknown,
                    f.Solar,
                    [.. f.Periods.Select(p => Period(f.NodeId, p))]
                );
            }),
        ];
    }

    private static IEnumerable<Instant> NightHours(NightGapPeriod period)
    {
        for (
            var start = HistoryRetention.Hour(period.SilentFrom);
            start <= period.ReturnedAt;
            start += Duration.FromHours(1)
        )
        {
            yield return start;
        }
    }

    public async Task<ImmutableArray<PropagationObservation>> ReadPropagationAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var members =
            from m in db.PropagationMembers.AsNoTracking()
            join link in VisibleDistantLinks(db, includeHistoricalPolicy: true)
                on m.FindingId equals link.Id
            select new { Member = m, Link = link };
        var visible =
            from f in db.PropagationFindings
            where f.RecoveredAt != null || f.MinimumHopPrefixBytes == policy.MinimumBytes
            where members.Count(x => x.Member.PropagationId == f.Id) >= 3
            select new Entry<PropagationFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        if (rows.Length == 0)
        {
            return [];
        }
        var ids = rows.Select(r => r.Id).ToArray();
        var details = await members
            .Where(x => ids.Contains(x.Member.PropagationId))
            .OrderBy(x => x.Member.FirstObserved)
            .ThenBy(x => x.Member.FindingId)
            .ToArrayAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);
        var byEvent = details.ToLookup(x => x.Member.PropagationId);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                var links = byEvent[f.Id].ToArray();
                var anchor = links[0].Member;
                var areas = links
                    .Select(x => x.Member)
                    .Select(m =>
                    {
                        var sourceDistance = DistantLinkManager.DistanceKm(
                            anchor.FromLatitude,
                            anchor.FromLongitude,
                            m.FromLatitude,
                            m.FromLongitude
                        );
                        var targetDistance = DistantLinkManager.DistanceKm(
                            anchor.FromLatitude,
                            anchor.FromLongitude,
                            m.ToLatitude,
                            m.ToLongitude
                        );
                        return sourceDistance <= targetDistance
                            ? (From: m.FromArea, To: m.ToArea)
                            : (From: m.ToArea, To: m.FromArea);
                    })
                    .ToArray();
                return new PropagationObservation(
                    f.Id,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    anchor.FirstObserved,
                    links.Max(x => x.Member.LastObserved),
                    string.Join(", ", areas.Select(a => a.From).Distinct().Order()),
                    string.Join(", ", areas.Select(a => a.To).Distinct().Order()),
                    links.Any(x => x.Member.CoverageChanged),
                    links.Any(x => x.Member.PositionsChanged),
                    [
                        .. links.Select(x =>
                            Distant(x.Link) with
                            {
                                FirstObserved = x.Member.FirstObserved,
                                LastObserved = x.Member.LastObserved,
                                ActiveHours = x.Member.ActiveHours,
                                Receptions = x.Member.Receptions,
                            }
                        ),
                    ]
                );
            }),
        ];
    }

    private IQueryable<Entry<DistantLinkFinding>> VisibleDistantLinks(
        TrackingDbContext db,
        bool includeHistoricalPolicy = false
    ) =>
        from f in db.DistantLinkFindings
        join source in db.MeshNodes on f.FromNodeId equals source.Id
        join target in db.MeshNodes on f.ToNodeId equals target.Id
        where
            !db.IdentityPolicies.Any(p =>
                p.PublicKey == source.PublicKey || p.PublicKey == target.PublicKey
            )
        where
            includeHistoricalPolicy
            || f.RecoveredAt != null
            || f.MinimumHopPrefixBytes == policy.MinimumBytes
        select new Entry<DistantLinkFinding>
        {
            Id = f.Id,
            Recovered = f.RecoveredAt != null,
            Time = f.RecoveredAt ?? f.DetectedAt,
            Finding = f,
            Name = source.Name,
            ToName = target.Name,
        };

    public async Task<ImmutableArray<DistantFinding>> ReadDistantLinksAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var rows = await ReadPageAsync(VisibleDistantLinks(db), input, cancellationToken);
        return [.. rows.Select(Distant)];
    }

    private static DistantFinding Distant(Entry<DistantLinkFinding> row)
    {
        var f = row.Finding;
        return new DistantFinding(
            f.Id,
            f.FromNodeId,
            f.ToNodeId,
            row.Name,
            row.ToName,
            LinkEvidence(f.Evidence),
            f.DetectedAt,
            f.CheckedAt,
            f.RecoveredAt,
            f.FirstObserved,
            f.LastObserved,
            f.Receptions,
            f.ActiveHours,
            f.PriorCoveredHours,
            f.MinimumHopPrefixBytes,
            f.DistanceKm,
            f.ThresholdKm,
            f.FromLocationSource,
            f.ToLocationSource,
            f.HistoryUnknown
        );
    }

    public async Task<ImmutableArray<RouteFinding>> ReadRouteChangesAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.RouteChangeFindings
            join source in db.MeshNodes on f.FromNodeId equals source.Id
            join target in db.MeshNodes on f.ToNodeId equals target.Id
            join via in db.MeshNodes on f.BridgeNodeId equals via.Id into bridges
            from bridge in bridges.DefaultIfEmpty()
            where
                !db.IdentityPolicies.Any(p =>
                    p.PublicKey == source.PublicKey
                    || p.PublicKey == target.PublicKey
                    || (bridge != null && p.PublicKey == bridge.PublicKey)
                )
            where f.RecoveredAt != null || f.MinimumHopPrefixBytes == policy.MinimumBytes
            select new Entry<RouteChangeFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = source.Name,
                ToName = target.Name,
                BridgeName = bridge == null ? null : bridge.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new RouteFinding(
                    f.Id,
                    f.FromNodeId,
                    f.ToNodeId,
                    row.Name,
                    row.ToName,
                    f.BridgeNodeId,
                    row.BridgeName,
                    f.MinimumHopPrefixBytes,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.BaselineFrom,
                    f.BaselineTo,
                    f.CoverageUnknown,
                    f.BaselineCoveredHours,
                    f.RecentCoveredHours,
                    f.PreviousHops,
                    f.CurrentHops,
                    f.PreviousAlternatives,
                    f.CurrentAlternatives
                );
            }),
        ];
    }

    public async Task<ImmutableArray<LinkFinding>> ReadLinksAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.LinkDeclineFindings
            join source in db.MeshNodes on f.FromNodeId equals source.Id
            join target in db.MeshNodes on f.ToNodeId equals target.Id
            where
                !db.IdentityPolicies.Any(p =>
                    p.PublicKey == source.PublicKey || p.PublicKey == target.PublicKey
                )
            where f.RecoveredAt != null || f.MinimumHopPrefixBytes == policy.MinimumBytes
            select new Entry<LinkDeclineFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = source.Name,
                ToName = target.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                var evidence = LinkEvidence(f.Evidence);
                return new LinkFinding(
                    f.Id,
                    f.FromNodeId,
                    f.ToNodeId,
                    row.Name,
                    row.ToName,
                    evidence,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.BaselineFrom,
                    f.LastObserved,
                    f.RecentHours,
                    f.BaselineHours,
                    f.RecentCoveredHours,
                    f.BaselineCoveredHours,
                    f.MinimumHopPrefixBytes,
                    f.CoverageUnknown,
                    f.Lost
                );
            }),
        ];
    }

    public async Task<ImmutableArray<ForwardingFinding>> ReadForwardingAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.ForwardingDeclineFindings
            join n in db.MeshNodes on f.NodeId equals n.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey)
            where
                f.RecoveredAt != null
                || (
                    n.Role == NodeRole.Repeater
                    && f.MinimumHopPrefixBytes == policy.MinimumBytes
                    && !db.Observers.Any(o => o.PublicKey == n.PublicKey)
                    && !db.RepeaterActivityFindings.Any(a => a.NodeId == n.Id && a.Open == true)
                )
            select new Entry<ForwardingDeclineFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = n.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new ForwardingFinding(
                    f.Id,
                    f.NodeId,
                    row.Name,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.LastAdvert,
                    f.Forwarded,
                    f.ExpectedForwarded,
                    f.RegionalTraffic,
                    f.ExpectedRegionalTraffic,
                    f.ReportingObservers,
                    f.UsualObservers,
                    f.BaselineDays,
                    f.MinimumHopPrefixBytes,
                    f.InsufficientEvidence
                );
            }),
        ];
    }

    public async Task<ImmutableArray<RepeaterFinding>> ReadRepeatersAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.RepeaterActivityFindings
            join n in db.MeshNodes on f.NodeId equals n.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey)
            where
                f.RecoveredAt != null
                || (
                    n.Role == NodeRole.Repeater
                    && f.MinimumHopPrefixBytes == policy.MinimumBytes
                    && !db.Observers.Any(o => o.PublicKey == n.PublicKey)
                )
            select new Entry<RepeaterActivityFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = n.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new RepeaterFinding(
                    f.Id,
                    f.NodeId,
                    row.Name,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.LastAdvert,
                    f.LastForwarding,
                    f.LimitSeconds,
                    f.ReportingObservers,
                    f.UsualObservers,
                    f.MinimumHopPrefixBytes,
                    f.CoverageUnknown
                );
            }),
        ];
    }

    public async Task<ImmutableArray<ReceptionFinding>> ReadReceptionsAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.ObserverReceptionFindings
            join o in db.Observers on f.ObserverId equals o.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == o.PublicKey)
            // Defer to the minute-level report check without inventing a recovery.
            where
                f.RecoveredAt != null
                || !db.ObserverReportFindings.Any(report =>
                    report.ObserverId == o.Id && report.Open == true
                )
            select new Entry<ObserverReceptionFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Time = f.RecoveredAt ?? f.DetectedAt,
                Finding = f,
                Name = o.Name,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new ReceptionFinding(
                    f.Id,
                    f.ObserverId,
                    row.Name,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.From,
                    f.To,
                    f.BaselineFrom,
                    f.BaselineTo,
                    f.Receptions,
                    f.ExpectedReceptions,
                    f.PeerReceptions,
                    f.BaselineDays,
                    f.PeerCount,
                    f.NoiseFloor,
                    f.MinimumRssi,
                    f.MaximumRssi,
                    f.InsufficientEvidence
                );
            }),
        ];
    }

    public async Task<ImmutableArray<Finding>> ReadAsync(
        Page input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await databases.CreateDbContextAsync(cancellationToken);
        var visible =
            from f in db.ObserverReportFindings
            join o in db.Observers on f.ObserverId equals o.Id
            where !db.IdentityPolicies.Any(p => p.PublicKey == o.PublicKey)
            select new Entry<ObserverReportFinding>
            {
                Id = f.Id,
                Recovered = f.RecoveredAt != null,
                Finding = f,
                Name = o.Name,
                Time = f.RecoveredAt ?? f.DetectedAt,
            };
        var rows = await ReadPageAsync(visible, input, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var f = row.Finding;
                return new Finding(
                    f.Id,
                    f.ObserverId,
                    row.Name,
                    [.. f.RegionCodes],
                    f.Assessment,
                    f.Severity,
                    f.DetectedAt,
                    f.CheckedAt,
                    f.RecoveredAt,
                    f.LastStatusArrival,
                    f.LastPacketArrival,
                    f.ExpectedStatusSeconds,
                    f.ExpectedPacketSeconds
                );
            }),
        ];
    }
}
