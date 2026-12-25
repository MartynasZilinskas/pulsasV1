using System.Security.Cryptography;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Control;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using static Pulsas.PacketProcessing.Contracts.Nodes.IIdentityDeletionManager;

namespace Pulsas.PacketProcessing.Core.Nodes;

public record BackupHandling(string? Policy)
{
    public bool Confirmed => Policy is "NoCopies" or "ManagedExpiryAndRestore";
}

public partial class IdentityDeletionManager(
    IDbContextFactory<TrackingDbContext> factory,
    ITrafficCompactionManager traffic,
    NodeLifecyclePolicy lifecycle,
    BackupHandling backups,
    IClock clock
) : IIdentityDeletionManager
{
    private class Plan(string key, Guid? node, Guid? observer)
    {
        public string Key { get; } = key;
        public Guid? Node { get; } = node;
        public Guid? Observer { get; } = observer;
        public HashSet<Guid> Contents { get; } = [];
        public HashSet<string> Groups { get; } = [];
        public HashSet<Guid> Packets { get; } = [];
        public HashSet<Guid> Receptions { get; } = [];
        public HashSet<Guid> Observations { get; } = [];
        public Dictionary<Guid, PathAssessmentResult> Revisions { get; } = [];
        public HashSet<Guid> FindingIds { get; } = [];
        public List<(string Table, long Id)> Queue { get; } = [];
        public bool Pending { get; set; }
        public string? Blocker { get; set; }

        public bool Matches(string other) => Key.Equals(other, StringComparison.OrdinalIgnoreCase);
    }

    public Task<Either<Refused, Report>> DeleteAsync(
        Request request,
        CancellationToken cancellationToken
    ) => RunAsync(request, null, cancellationToken);

    private static async Task InspectAsync(
        TrackingDbContext db,
        Plan plan,
        byte[] key,
        CancellationToken cancellationToken
    )
    {
        var candidates = db.PacketContents.Where(c =>
            c.VerifiedAdvertKey == plan.Key
            || (c.Type == PacketType.Control && IdentityPolicy.Slice(c.Payload, 7, 32) == key)
            || (c.Type == PacketType.Advert && IdentityPolicy.Slice(c.Payload, 1, 32) == key)
            || (
                c.Type == PacketType.AnonymousRequest
                && IdentityPolicy.Slice(c.Payload, 2, 32) == key
            )
        );
        foreach (
            var content in await candidates
                .Select(c => new
                {
                    c.Id,
                    c.Type,
                    c.PayloadVersion,
                    c.PayloadHash,
                    c.Payload,
                })
                .ToArrayAsync(cancellationToken)
        )
        {
            if (
                content.Type == PacketType.Control
                && !Identifies(content.Type, content.Payload, key)
            )
            {
                plan.Blocker = "Full key in unrecognized control evidence. Review before removal.";
                continue;
            }
            plan.Contents.Add(content.Id);
            plan.Groups.Add(
                $"{(byte)content.Type}:{content.PayloadVersion}:{Convert.ToHexStringLower(content.PayloadHash)}"
            );
        }
        var contents = db.PacketContents.Where(c => plan.Contents.Contains(c.Id));
        var target = db.MeshPackets.Where(p => plan.Contents.Contains(p.ContentId));
        plan.Packets.UnionWith(await target.Select(p => p.Id).ToArrayAsync(cancellationToken));
        var receptions = db.MeshPacketReceptions.Where(r =>
            r.ObserverId == plan.Observer
            || (r.PacketId.HasValue && plan.Packets.Contains(r.PacketId.Value))
        );
        plan.Receptions.UnionWith(
            await receptions.Select(r => r.Id).ToArrayAsync(cancellationToken)
        );
        var raw = db
            .MeshPacketReceptions.Where(r => r.PacketId == null && r.RawPacket != null)
            .Select(r => new { r.Id, r.RawPacket });
        await foreach (var row in raw.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (row.RawPacket.AsSpan().IndexOf(key) >= 0)
            {
                if (!plan.Receptions.Contains(row.Id))
                {
                    plan.Blocker =
                        "Full key in unlinked raw evidence. Resolve ownership before removal.";
                }
            }
        }
        var retired = db.MeshPackets.Where(p =>
            db.MeshPacketReceptions.Any(r => r.PacketId == p.Id && r.ObserverId == plan.Observer)
            && !db.MeshPacketReceptions.Any(r =>
                r.PacketId == p.Id && r.ObserverId != plan.Observer
            )
        );
        plan.Packets.UnionWith(await retired.Select(p => p.Id).ToArrayAsync(cancellationToken));
        plan.Observations.UnionWith(
            await db
                .NeighbourObservations.Where(o =>
                    o.ObserverId == plan.Observer
                    || o.AdvertiserNodeId == plan.Node
                    || plan.Receptions.Contains(o.SourceReceptionId)
                )
                .Select(o => o.Id)
                .ToArrayAsync(cancellationToken)
        );
        if (
            await contents.AnyAsync(c => c.ChatMessageId != null, cancellationToken)
            || await db.ChatMessages.AnyAsync(
                m =>
                    m.Text.ToLower().Contains(plan.Key)
                    || (
                        m.ClaimedSenderName != null
                        && m.ClaimedSenderName.ToLower().Contains(plan.Key)
                    ),
                cancellationToken
            )
            || await db.DeviceMeasurements.AnyAsync(
                m =>
                    m.ContentId.HasValue
                    && plan.Contents.Contains(m.ContentId.Value)
                    && m.NodeId != plan.Node,
                cancellationToken
            )
        )
        {
            plan.Blocker =
                "Identifying evidence is shared with another message or measurement. Resolve it before removal.";
        }
        // Findings cascade with the observer row. Collecting their ids keeps the
        // preview honest and the residual check independent of the cascade.
        plan.FindingIds.UnionWith(
            await db
                .ObserverReportFindings.Where(f => f.ObserverId == plan.Observer)
                .Select(f => f.Id)
                .Concat(
                    db.ObserverReceptionFindings.Where(f => f.ObserverId == plan.Observer)
                        .Select(f => f.Id)
                )
                .Concat(
                    db.RepeaterActivityFindings.Where(f => f.NodeId == plan.Node).Select(f => f.Id)
                )
                .Concat(
                    db.ForwardingDeclineFindings.Where(f => f.NodeId == plan.Node).Select(f => f.Id)
                )
                .Concat(db.NightGapFindings.Where(f => f.NodeId == plan.Node).Select(f => f.Id))
                .Concat(db.RoutingLoopFindings.Where(f => f.NodeId == plan.Node).Select(f => f.Id))
                .Concat(
                    db.RouteChangeFindings.Where(f =>
                            f.FromNodeId == plan.Node
                            || f.ToNodeId == plan.Node
                            || (plan.Node != null && f.BridgeNodeId == plan.Node)
                        )
                        .Select(f => f.Id)
                )
                .Concat(
                    db.PropagationMembers.Where(m =>
                            m.Finding.FromNodeId == plan.Node || m.Finding.ToNodeId == plan.Node
                        )
                        .Select(m => m.PropagationId)
                )
                .Concat(
                    db.DistantLinkFindings.Where(f =>
                            f.FromNodeId == plan.Node || f.ToNodeId == plan.Node
                        )
                        .Select(f => f.Id)
                )
                .Concat(
                    db.LinkDeclineFindings.Where(f =>
                            f.FromNodeId == plan.Node || f.ToNodeId == plan.Node
                        )
                        .Select(f => f.Id)
                )
                .ToArrayAsync(cancellationToken)
        );
        await InspectSnapshotsAsync(db, plan, cancellationToken);
        await InspectDeliveryAsync(db, plan, cancellationToken);
    }

    private static bool Identifies(
        PacketType type,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> key
    ) =>
        type switch
        {
            PacketType.Advert => payload.StartsWith(key),
            PacketType.AnonymousRequest => payload.Length > 0 && payload[1..].StartsWith(key),
            PacketType.Control => ControlCodec.TryDecode(payload, out var control)
                && control.Discovery is DiscoveryResponse response
                && response.Key.AsSpan().SequenceEqual(key),
            _ => false,
        };

    public async Task<Expiry> ExpireAsync(Instant now, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var candidates = await db
            .MeshNodes.Where(n =>
                n.Role != null
                && n.AdvertMetadataTimestamp != null
                && !db.Observers.Any(o => o.PublicKey == n.PublicKey)
            )
            .Select(n => new
            {
                n.PublicKey,
                Candidate = new Candidate(n.Id, n.Role!.Value, n.AdvertMetadataTimestamp!.Value),
            })
            .ToArrayAsync(cancellationToken);
        var removed = 0;
        var deferred = 0;
        foreach (var row in candidates.Where(c => Due(c.Candidate, now)))
        {
            if (!backups.Confirmed)
            {
                deferred++;
                continue;
            }
            var result = await RunAsync(
                new(Convert.ToHexStringLower(row.PublicKey), false, default),
                row.Candidate,
                cancellationToken
            );
            if (result.Match(left: _ => false, right: r => r.Applied))
            {
                removed++;
            }
            else
            {
                deferred++;
            }
        }
        return new(removed, deferred);
    }

    private bool Due(Candidate candidate, Instant now) =>
        lifecycle
            .Evaluate(candidate.Role, candidate.AdvertAt, false, now)
            .Match(none: () => false, some: value => value.State == NodeLifecycleState.DeletionDue);

    private async Task<Either<Refused, Report>> RunAsync(
        Request request,
        Candidate? expiry,
        CancellationToken cancellationToken
    )
    {
        static Either<Refused, Report> Reject(string reason) =>
            Either<Refused, Report>.Left(new(reason));
        if (request.Key.Length != 64 || !request.Key.All(char.IsAsciiHexDigit))
        {
            return Reject("Expected a full 32-byte public key.");
        }
        var key = request.Key.ToLowerInvariant();
        var bytes = Convert.FromHexString(key);
        var apply = expiry != null || request.Confirmation != Option<string>.None;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await IdentityGate.AcquireAsync(db, apply, cancellationToken);
        var node = await db
            .MeshNodes.AsNoTracking()
            .SingleOrDefaultAsync(n => n.PublicKey == bytes, cancellationToken);
        var observer = await db
            .Observers.Where(o => o.PublicKey == bytes)
            .Select(o => (Guid?)o.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (
            expiry != null
            && (
                node?.Id != expiry.NodeId
                || observer != null
                || node.Role != expiry.Role
                || node.AdvertMetadataTimestamp != expiry.AdvertAt
                || !Due(expiry, clock.GetCurrentInstant())
            )
        )
        {
            return Reject("Identity recovered, changed or acts as an observer.");
        }
        var policy = await db.IdentityPolicies.SingleOrDefaultAsync(
            p => p.PublicKey == bytes,
            cancellationToken
        );
        var plan = new Plan(key, node?.Id, observer);
        await InspectAsync(db, plan, bytes, cancellationToken);
        var measurements = db.DeviceMeasurements.Where(m => m.NodeId == plan.Node);
        var telemetry = db.TelemetryHours.Where(h =>
            plan.Node != null && (h.NodeId == plan.Node || h.ReporterNodeId == plan.Node)
        );
        var boundaries = db.TelemetryBoundaries.Where(b => b.NodeId == plan.Node);
        var markers = db.RemovedSensorAdverts.Where(m => m.NodeId == plan.Node);
        var reporters = db.DeviceMeasurements.Where(m =>
            plan.Node != null && m.ReporterNodeId == plan.Node && m.NodeId != plan.Node
        );
        var width = Duration.FromHours(1);
        var changed = plan.Revisions.Keys.Concat(plan.Receptions).ToArray();
        var changedHours = await db
            .MeshPacketReceptions.Where(r => changed.Contains(r.Id))
            .Select(r => ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
            .Distinct()
            .ToArrayAsync(cancellationToken);
        // Rebuild hours whose directed-link rows name the removed node or listener,
        // even when no reception of this identity falls in that hour. Rows known
        // only by an anonymous first-hop prefix are not identity evidence.
        var removedNode = plan.Node;
        var removedObserver = plan.Observer;
        var linkHours = await db
            .LinkTrafficHours.Where(row =>
                (
                    removedNode != null
                    && (row.FromNodeId == removedNode || row.ToNodeId == removedNode)
                ) || (removedObserver != null && row.ListenerId == removedObserver)
            )
            .Select(row => row.Start)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var hours = changedHours.Union(linkHours).Order().ToArray();
        var identified =
            await db.ObserverTrafficHours.CountAsync(
                h => h.ObserverId == observer,
                cancellationToken
            )
            + await db.RelayTrafficHours.CountAsync(h => h.NodeId == plan.Node, cancellationToken)
            + linkHours.Length
            + await telemetry.CountAsync(cancellationToken);
        var report = new Report(
            key,
            plan.Node,
            observer,
            policy?.Excluded == true,
            request.Block || policy?.Blocked == true,
            plan.Receptions.Count,
            plan.Packets.Count,
            plan.Contents.Count,
            await measurements.CountAsync(cancellationToken)
                + await markers.CountAsync(cancellationToken),
            await reporters.CountAsync(cancellationToken),
            plan.Observations.Count,
            plan.Revisions.Count,
            plan.FindingIds.Count,
            plan.Queue.Count,
            identified,
            await db.TrafficPruningHours.CountAsync(cancellationToken),
            "",
            plan.Blocker
                ?? (
                    !backups.Confirmed
                        ? "Backup expiration and restore handling not confirmed."
                        : null
                ),
            false
        );
        var preview = Convert.ToHexStringLower(
            SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        report,
                        request.Block,
                        backups.Policy,
                        node?.AdvertMetadataTimestamp,
                        node?.Role,
                        node?.LatestAdvertPacketId,
                        Contents = plan.Contents.Order(),
                        Observations = plan.Observations.Order(),
                        Markers = await markers
                            .Select(m => m.PayloadHash)
                            .Order()
                            .ToArrayAsync(cancellationToken),
                        Telemetry = await telemetry
                            .Select(h => h.Id)
                            .Order()
                            .ToArrayAsync(cancellationToken),
                        PrunedBefore = await boundaries
                            .Select(b => (Instant?)b.PrunedBefore)
                            .SingleOrDefaultAsync(cancellationToken)
                            is { } floor
                            ? floor.ToUnixTimeTicks()
                            : (long?)null,
                        Samples = await measurements
                            .Concat(reporters)
                            .Select(m => m.Id)
                            .Order()
                            .ToArrayAsync(cancellationToken),
                        Receptions = plan.Receptions.Order(),
                        Packets = plan.Packets.Order(),
                        Revisions = plan.Revisions.Keys.Order(),
                        Findings = plan.FindingIds.Order(),
                        Queue = plan.Queue.Select(q => new { q.Table, q.Id }),
                    }
                )
            )
        );
        report = report with { Preview = preview };
        if (!apply)
        {
            return report;
        }
        if (report.Blocker != null)
        {
            return Reject(report.Blocker);
        }
        if (expiry == null && request.Confirmation != Option.Some(preview))
        {
            return Reject(
                "Preview does not match this operation or current evidence. Preview again."
            );
        }
        if (expiry != null && plan.Pending)
        {
            return Reject("Delivery pending; defer expiration.");
        }
        var inputs = db.MeshPacketReceptions.Where(r =>
            hours.Contains(ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
        );
        await inputs.ExecuteUpdateAsync(
            set => set.SetProperty(r => r.TrafficCompacted, r => r.TrafficCompacted),
            cancellationToken
        );
        var pruned = await db
            .TrafficPruningHours.Where(h => hours.Contains(h.Start))
            .Select(h => h.Start)
            .ToArrayAsync(cancellationToken);
        var rebuild = hours.Except(pruned).ToArray();
        await TrafficCoverage.InvalidateAsync(
            inputs.Where(r =>
                rebuild.Contains(ArrivalBuckets.Bin(width, r.ArrivedAt, NodaConstants.UnixEpoch))
            ),
            cancellationToken
        );
        await db
            .TrafficHours.Where(h => rebuild.Contains(h.Start))
            .ExecuteDeleteAsync(cancellationToken);
        await RemoveCopiesAsync(db, plan, cancellationToken);
        await RewriteAsync(db, plan, cancellationToken);
        await reporters.ExecuteUpdateAsync(
            set => set.SetProperty(m => m.ReporterNodeId, (Guid?)null),
            cancellationToken
        );
        await measurements.ExecuteDeleteAsync(cancellationToken);
        await db
            .MeshNodes.Where(n => n.Id == plan.Node)
            .ExecuteUpdateAsync(
                set => set.SetProperty(n => n.LatestAdvertPacketId, (Guid?)null),
                cancellationToken
            );
        if (
            await PacketRetentionManager.RetireAsync(
                db,
                [.. plan.Receptions],
                [.. plan.Packets],
                cancellationToken
            ) != plan.Receptions.Count
        )
        {
            return Reject(
                "Unresolved shared dependency or concurrent cleanup. No deletion committed."
            );
        }
        await db
            .PacketContents.Where(c => plan.Contents.Contains(c.Id))
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .ReceptionTypeCounts.Where(c => c.ObserverId == observer)
            .ExecuteDeleteAsync(cancellationToken);
        await db
            .DailyReceptionTypeCounts.Where(c => c.ObserverId == observer)
            .ExecuteDeleteAsync(cancellationToken);
        await db.Observers.Where(o => o.Id == observer).ExecuteDeleteAsync(cancellationToken);
        await db.MeshNodes.Where(n => n.Id == plan.Node).ExecuteDeleteAsync(cancellationToken);
        await db
            .PropagationFindings.Where(f => plan.FindingIds.Contains(f.Id) && f.Members.Count < 3)
            .ExecuteDeleteAsync(cancellationToken);
        if (report.RetainBlock)
        {
            if (policy == null)
            {
                policy = new() { PublicKey = bytes };
                db.IdentityPolicies.Add(policy);
            }
            policy.Blocked = true;
            policy.Excluded = false;
        }
        else if (policy != null)
        {
            db.IdentityPolicies.Remove(policy);
        }
        await db.SaveChangesAsync(cancellationToken);
        var residual = new Plan(key, plan.Node, plan.Observer);
        residual.Groups.UnionWith(plan.Groups);
        await InspectAsync(db, residual, bytes, cancellationToken);
        if (
            residual.Blocker != null
            || residual.Queue.Count
                + residual.Revisions.Count
                + residual.Receptions.Count
                + residual.Contents.Count
                + residual.Observations.Count
                + residual.FindingIds.Count
                > 0
            || await measurements.AnyAsync(cancellationToken)
            || await reporters.AnyAsync(cancellationToken)
            || await telemetry.AnyAsync(cancellationToken)
            || await boundaries.AnyAsync(cancellationToken)
            || await markers.AnyAsync(cancellationToken)
        )
        {
            return Reject("Identifying evidence remains. No deletion committed.");
        }
        await IdentityGate.InvalidateTopologyAsync(db, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        foreach (var hour in rebuild)
        {
            await traffic.CompactAsync(new(hour, clock.GetCurrentInstant()), cancellationToken);
        }
        return report with { Applied = true };
    }
}
