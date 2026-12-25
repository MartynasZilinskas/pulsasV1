using System.Collections.Immutable;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Nodes.IIdentityPolicyManager;

namespace Pulsas.PacketProcessing.Core.Nodes;

public class IdentityPolicyManager(
    IDbContextFactory<TrackingDbContext> factory,
    ITrafficCompactionManager traffic,
    IClock clock
) : IIdentityPolicyManager
{
    public async Task<Either<Rejected, Report>> RunAsync(
        Request request,
        Option<string> confirmation,
        CancellationToken cancellationToken
    )
    {
        var (action, key, evidence, position) = request;
        if (
            key.Length != 64
            || !key.All(char.IsAsciiHexDigit)
            || !Enum.IsDefined(action)
            || (action is Operation.RemoveSample or Operation.InvalidateHop) != evidence.HasValue
            || (action == Operation.InvalidateHop) != position.HasValue
            || position < 0
            || evidence == Guid.Empty
        )
        {
            return Either<Rejected, Report>.Left(
                new("Expected full public key and exact evidence for the requested operation.")
            );
        }
        key = key.ToLowerInvariant();
        var apply = confirmation != Option<string>.None;
        if (apply && confirmation != Option.Some(key))
        {
            return Either<Rejected, Report>.Left(
                new("Confirmation must repeat the complete lowercase public key.")
            );
        }
        var bytes = Convert.FromHexString(key);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await IdentityGate.AcquireAsync(db, apply, cancellationToken);
        var node = await db
            .MeshNodes.Where(n => n.PublicKey == bytes)
            .Select(n => (Guid?)n.Id)
            .SingleOrDefaultAsync(cancellationToken);
        var observer = await db
            .Observers.Where(o => o.PublicKey == bytes)
            .Select(o => (Guid?)o.Id)
            .SingleOrDefaultAsync(cancellationToken);
        var policy = await db.IdentityPolicies.SingleOrDefaultAsync(
            p => p.PublicKey == bytes,
            cancellationToken
        );
        var reports = db.MeshPacketReceptions.Where(r => r.ObserverId == observer);
        var adverts = db.MeshPacketReceptions.Where(r =>
            db.VerifiedAdverts.Any(c =>
                c.Id == r.Packet!.ContentId && IdentityPolicy.Slice(c.Payload, 1, 32) == bytes
            )
        );
        var hops = db.ResolvedHops.Where(h => h.NodeId == node);
        var samples = db.DeviceMeasurements.Where(m =>
            !m.Removed && (m.NodeId == node || (node != null && m.ReporterNodeId == node))
        );
        var affected = db.MeshPacketReceptions.Where(r =>
            r.ObserverId == observer
            || adverts.Any(a => a.Id == r.Id)
            || hops.Any(h => h.ReceptionId == r.Id)
        );
        if (action == Operation.InvalidateHop)
        {
            affected = affected.Where(r => r.Id == evidence);
        }
        var width = Duration.FromHours(1);
        var hours =
            action == Operation.RemoveSample
                ? []
                : await affected
                    .Select(r => ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
                    .Distinct()
                    .Order()
                    .ToArrayAsync(cancellationToken);
        var report = new Report(
            key,
            node,
            observer,
            policy?.Excluded ?? false,
            policy?.Blocked ?? false,
            await reports.LongCountAsync(cancellationToken),
            await adverts.LongCountAsync(cancellationToken),
            await hops.LongCountAsync(cancellationToken),
            await samples.LongCountAsync(cancellationToken),
            hours.Length,
            await db.TrafficPruningHours.CountAsync(cancellationToken),
            "",
            0,
            0
        );
        string effect;
        if (action == Operation.RemoveSample)
        {
            var sample = await samples.SingleOrDefaultAsync(
                m => m.Id == evidence && m.NodeId == node,
                cancellationToken
            );
            if (sample == null)
            {
                return Either<Rejected, Report>.Left(
                    new(
                        "No retained sample for this target and ID. Individual corrections are unavailable after detail cleanup."
                    )
                );
            }

            effect =
                $"Erase {sample.Metric} from {sample.Source} at {sample.SampledAt}; retain replay marker. Telemetry recalculates on read.";
            if (apply)
            {
                var floor = await db
                    .TelemetryBoundaries.Where(b => b.NodeId == sample.NodeId)
                    .Select(b => (Instant?)b.PrunedBefore)
                    .SingleOrDefaultAsync(cancellationToken)
                    ?? Instant.MinValue;
                var outside = sample.SampledAt == null || sample.SampledAt < floor;
                if (outside && sample.ContentId is { } content)
                {
                    // This fragment is behind the pruning boundary and will never enter a
                    // normal cleanup page. Detach it without retaining the signed payload.
                    var hash = await db
                        .PacketContents.Where(c => c.Id == content)
                        .Select(c => c.PayloadHash)
                        .SingleAsync(cancellationToken);
                    if (
                        !await db.RemovedSensorAdverts.AnyAsync(
                            m => m.NodeId == sample.NodeId && m.PayloadHash == hash,
                            cancellationToken
                        )
                    )
                    {
                        db.RemovedSensorAdverts.Add(
                            new() { NodeId = sample.NodeId, PayloadHash = hash }
                        );
                    }
                    db.DeviceMeasurements.Remove(sample);
                }
                else
                {
                    await samples
                        .Where(m => m.Id == evidence)
                        .ExecuteUpdateAsync(
                            set =>
                                set.SetProperty(m => m.Removed, true)
                                    .SetProperty(m => m.Value, 0m)
                                    .SetProperty(m => m.Compacted, outside),
                            cancellationToken
                        );
                }
                if (sample.SampledAt is { } at && at >= floor)
                {
                    var start = HistoryRetention.Hour(at);
                    await db
                        .DeviceMeasurements.Where(m =>
                            m.NodeId == sample.NodeId && m.SampledAt >= start && m.Compacted
                        )
                        .ExecuteUpdateAsync(
                            set => set.SetProperty(m => m.Compacted, false),
                            cancellationToken
                        );
                    await db
                        .TelemetryHours.Where(h => h.NodeId == sample.NodeId && h.Start >= start)
                        .ExecuteDeleteAsync(cancellationToken);
                }
                if (
                    sample.Metric == DeviceMetric.Uptime
                    && sample.Source == MeasurementSource.ObserverStatus
                )
                {
                    var value = await samples
                        .Where(m =>
                            m.NodeId == node
                            && m.Source == sample.Source
                            && m.Metric == sample.Metric
                            && m.SampledAt >= floor
                        )
                        .OrderByDescending(m => m.SampledAt)
                        .Select(m => (long?)m.Value)
                        .FirstOrDefaultAsync(cancellationToken);
                    value ??= await db
                        .TelemetryHours.Where(h =>
                            h.NodeId == node
                            && h.Source == sample.Source
                            && h.Metric == sample.Metric
                            && h.Start < floor
                        )
                        .OrderByDescending(h => h.LastAt)
                        .Select(h => (long?)h.Last)
                        .FirstOrDefaultAsync(cancellationToken);
                    await db
                        .Observers.Where(o => o.Id == observer)
                        .ExecuteUpdateAsync(
                            set => set.SetProperty(o => o.DeviceUptimeSeconds, value),
                            cancellationToken
                        );
                }
            }
        }
        else if (action == Operation.InvalidateHop)
        {
            var credit = hops.Where(h => h.ReceptionId == evidence && h.Position == position);
            var assessment = db.ReceptionPathAssessments.Where(a =>
                a.ReceptionId == evidence && credit.Any()
            );
            var saved = await assessment
                .Select(a => new
                {
                    a.Result,
                    a.Reception.Packet!.PathPrefixWidth,
                    a.Reception.Packet.PathPrefixes,
                })
                .SingleOrDefaultAsync(cancellationToken);
            if (saved == null)
            {
                return Either<Rejected, Report>.Left(new("No retained matching selected hop."));
            }

            var original = PathAssessmentSnapshot.Restore(
                saved.Result,
                saved.PathPrefixWidth,
                saved.PathPrefixes
            );
            var hop = original.Hops.Single(h => h.Position == position);
            var selected = hop.Candidates.Single(c => c.Selected);
            if (selected.NodeId != node || selected.PublicKey != key)
            {
                return Either<Rejected, Report>.Left(
                    new("Saved selection does not match the key.")
                );
            }

            effect =
                $"Invalidate only reception {evidence} position {position}; do not select a replacement.";
            if (apply)
            {
                var corrected = hop with
                {
                    Outcome = PathHopOutcome.Unresolved,
                    Candidates = hop.Candidates.Replace(
                        selected,
                        selected with
                        {
                            Selected = false,
                        }
                    ),
                };
                var revised = original.Hops.Replace(hop, corrected);
                var result = PathAssessmentSnapshot.Write(
                    original with
                    {
                        Hops = revised,
                        Status = PathAssessmentManager.GetStatus(revised),
                    }
                );
                if (
                    await assessment.ExecuteUpdateAsync(
                        set => set.SetProperty(a => a.Result, result),
                        cancellationToken
                    ) != 1
                    || await credit.ExecuteDeleteAsync(cancellationToken) != 1
                )
                {
                    return Either<Rejected, Report>.Left(new("Evidence changed; preview again."));
                }

                if (position == 0)
                {
                    await db
                        .MeshPacketReceptions.Where(r => r.Id == evidence)
                        .ExecuteUpdateAsync(
                            set => set.SetProperty(r => r.FirstHopInvalidated, true),
                            cancellationToken
                        );
                }
            }
        }
        else
        {
            var excluded =
                action == Operation.Exclude || (action != Operation.Include && report.Excluded);
            var blocked =
                action == Operation.Block || (action != Operation.Unblock && report.Blocked);
            effect =
                $"Excluded={excluded}, blocked={blocked}. Retain evidence; rebuild eligible completed traffic hours.";
            if (apply && (excluded != report.Excluded || blocked != report.Blocked))
            {
                if (policy == null)
                {
                    policy = new() { PublicKey = bytes };
                    db.IdentityPolicies.Add(policy);
                }
                policy.Excluded = excluded;
                policy.Blocked = blocked;
                if (!excluded && !blocked)
                {
                    db.IdentityPolicies.Remove(policy);
                }
            }
        }
        report = report with { Effect = effect };
        if (!apply)
        {
            return report;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (hours.Length > 0)
        {
            var inputs = db.MeshPacketReceptions.Where(r =>
                hours.Contains(ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
            );
            // Wait out any first pruning page, then recheck its marker with a fresh snapshot.
            await inputs.ExecuteUpdateAsync(
                set => set.SetProperty(r => r.TrafficCompacted, r => r.TrafficCompacted),
                cancellationToken
            );
            await TrafficCoverage.InvalidateAsync(
                inputs.Where(r =>
                    !db.TrafficPruningHours.Any(p =>
                        p.Start == ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch)
                    )
                ),
                cancellationToken
            );
        }
        if (action != Operation.RemoveSample)
        {
            await IdentityGate.InvalidateTopologyAsync(db, cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        var now = clock.GetCurrentInstant();
        var rebuilt = 0;
        foreach (var start in hours)
        {
            if (
                await traffic.CompactAsync(new(start, now), cancellationToken)
                == ITrafficCompactionManager.Outcome.Completed
            )
            {
                rebuilt++;
            }
        }
        return report with { Rebuilt = rebuilt, Pending = hours.Length - rebuilt };
    }
}
