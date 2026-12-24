using System.Collections.Immutable;
using Funcky;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Composition;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathAssessmentManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IPathAssessmentManager.AssessReceptionError;

namespace Pulsas.PacketProcessing.Core.Paths;

public class PathAssessmentManager(TrackingDbContext database, IClock clock, HopPrefixPolicy policy)
    : IPathAssessmentManager
{
    private readonly string policyVersion = $"neighbours-reception-v2-min{policy.MinimumBytes}";

    public async Task<Either<AssessReceptionError, Unit>> AssessReceptionAsync(
        AssessReceptionInput input,
        CancellationToken cancellationToken
    )
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Path assessment requires the delivery transaction."
            );
        }
        return await Option
            .Some(input)
            .Where(async pending =>
                !await database.ReceptionPathAssessments.AnyAsync(
                    row => row.ReceptionId == pending.ReceptionId,
                    cancellationToken
                )
            )
            .Match(
                none: () => Task.FromResult<Either<AssessReceptionError, Unit>>(Unit.Value),
                some: pending => AssessPendingReceptionAsync(pending, cancellationToken)
            );
    }

    private Task<Either<AssessReceptionError, Unit>> AssessPendingReceptionAsync(
        AssessReceptionInput input,
        CancellationToken cancellationToken
    ) =>
        LoadReceptionAsync(input.ReceptionId, cancellationToken)
            .SelectMany(DecodeReception)
            .ToEither(new AssessReceptionError(new MissingReceptionPacket()))
            .SelectMany(decoded =>
                AssessDecodedReceptionAsync(
                    decoded.Reception,
                    decoded.Packet,
                    decoded.Frame,
                    cancellationToken
                )
            );

    private async Task<Option<MeshPacketReception>> LoadReceptionAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    ) =>
        Option.FromNullable(
            await database
                .MeshPacketReceptions.AsNoTracking()
                .Include(row => row.Observer)
                .Include(row => row.Packet)
                    .ThenInclude(packet => packet!.Content)
                .SingleOrDefaultAsync(row => row.Id == receptionId, cancellationToken)
        );

    private static Option<DecodedReception> DecodeReception(MeshPacketReception reception) =>
        Option
            .FromNullable(reception.Packet)
            .Select(storedPacket => new ReceptionPacket(
                storedPacket.Id,
                storedPacket.ContentId,
                [.. storedPacket.RawPacket],
                Convert.ToHexStringLower(reception.Observer.PublicKey),
                reception.Association != PacketAssociation.Unverified
            ))
            .Select(packet =>
                PacketCodec
                    .Decode(packet.RawPacket.AsSpan())
                    .Select(frame => new DecodedReception(reception, packet, frame))
                    .GetOrElse(error =>
                        throw new InvalidOperationException(
                            $"Stored packet cannot be decoded: {error}."
                        )
                    )
            );

    private record DecodedReception(
        MeshPacketReception Reception,
        ReceptionPacket Packet,
        MeshCorePacket Frame
    );

    private async Task<Either<AssessReceptionError, Unit>> AssessDecodedReceptionAsync(
        MeshPacketReception reception,
        ReceptionPacket packet,
        MeshCorePacket frame,
        CancellationToken cancellationToken
    )
    {
        var kind = GetPathKind(frame);
        var unsupported = GetUnsupportedStatus(frame, kind);
        var isSupported = unsupported == Option<PathAssessmentStatus>.None;
        var assessedAt = clock.GetCurrentInstant();
        var advertiser =
            packet.HasRecordedAssociation
            && isSupported
            && (frame.PathCount == 0 || frame.PathWidth >= policy.MinimumBytes)
                ? VerifiedAdvertiser(reception.Packet!.Content)
                : Option<string>.None;
        var hops =
            isSupported && frame.PathCount > 0
                ? await AssessPathAsync(packet, frame, advertiser, cancellationToken)
                : ImmutableArray<PathHopAssessment>.Empty;

        return await SaveAssessmentAsync(
            reception,
            frame,
            assessedAt,
            new PathAssessmentResult(kind, unsupported.GetOrElse(() => GetStatus(hops)), hops),
            advertiser,
            cancellationToken
        );
    }

    private async Task<Either<AssessReceptionError, Unit>> SaveAssessmentAsync(
        MeshPacketReception reception,
        MeshCorePacket frame,
        Instant assessedAt,
        PathAssessmentResult result,
        Option<string> advertiser,
        CancellationToken cancellationToken
    )
    {
        await advertiser
            .Select(key => StageObservationAsync(reception, frame, key, cancellationToken))
            .GetOrElse(() => Task.CompletedTask);
        database.ReceptionPathAssessments.Add(
            new ReceptionPathAssessment
            {
                ReceptionId = reception.Id,
                AssessedAt = assessedAt,
                PolicyVersion = policyVersion,
                AdmitsNeighbourEvidence = advertiser != Option<string>.None,
                Result = PathAssessmentSnapshot.Write(result),
                HopsProjected = true,
            }
        );
        if (result.Status is PathAssessmentStatus.Resolved or PathAssessmentStatus.Partial)
        {
            database.ResolvedHops.AddRange(
                ResolvedHopProjection.Select(reception.Id, PathAssessmentSnapshot.Summarize(result))
            );
        }

        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            return Either<AssessReceptionError, Unit>.Left(new SaveFailed(exception));
        }
        return Unit.Value;
    }

    private static PathAssessmentKind GetPathKind(MeshCorePacket frame) =>
        frame.PacketType == PacketType.Trace ? PathAssessmentKind.TraceProgress
        : frame.RouteType is RouteType.Flood or RouteType.TransportFlood
            ? PathAssessmentKind.FloodHistory
        : PathAssessmentKind.DirectRemainingRoute;

    private static Option<PathAssessmentStatus> GetUnsupportedStatus(
        MeshCorePacket frame,
        PathAssessmentKind kind
    )
    {
        if (!frame.IsSupportedVersion)
        {
            return PathAssessmentStatus.UnsupportedVersion;
        }
        else if (frame.PacketType == PacketType.Trace)
        {
            return PathAssessmentStatus.UnsupportedTraceAssessment;
        }
        else if (!frame.IsSupportedPathWidth)
        {
            return PathAssessmentStatus.UnsupportedWidth;
        }
        else if (kind != PathAssessmentKind.FloodHistory)
        {
            return PathAssessmentStatus.UnsupportedDirectAssessment;
        }
        else
        {
            return Option<PathAssessmentStatus>.None;
        }
    }

    private async Task<ImmutableArray<PathHopAssessment>> AssessPathAsync(
        ReceptionPacket packet,
        MeshCorePacket frame,
        Option<string> advertiser,
        CancellationToken cancellationToken
    )
    {
        var prefixes = Enumerable
            .Range(0, frame.PathCount)
            .Select(i =>
                Convert.ToHexStringLower(frame.Path.AsSpan(i * frame.PathWidth, frame.PathWidth))
            )
            .ToImmutableArray();
        await AttachPathAsync(packet, frame, prefixes, cancellationToken);
        if (frame.PathWidth < policy.MinimumBytes)
        {
            return
            [
                .. prefixes.Select(
                    (prefix, position) =>
                        new PathHopAssessment(
                            position,
                            frame.PathWidth,
                            prefix,
                            PathHopOutcome.PolicyExcluded,
                            []
                        )
                ),
            ];
        }
        var knowledge = await LoadKnowledgeAsync(packet, frame, advertiser, cancellationToken);
        var matches = new Dictionary<string, CatalogueNode[]>(StringComparer.Ordinal);
        CatalogueNode[] Candidates(string prefix)
        {
            if (!matches.TryGetValue(prefix, out var result))
            {
                matches[prefix] = result = [
                    .. knowledge
                        .Nodes.Where(n => n.Key.StartsWith(prefix, StringComparison.Ordinal))
                        .OrderBy(n => n.Key, StringComparer.Ordinal),
                ];
            }
            return result;
        }

        var sets = prefixes.Select(Candidates).ToArray();
        var edges = IndexDirectedObservations(knowledge.Observations, Candidates);
        var observer = packet.HasRecordedAssociation
            ? Option.Some(packet.ObserverKey)
            : Option<string>.None;
        ImmutableArray<PathHopAssessment> hops =
        [
            .. prefixes.Select(
                (prefix, position) =>
                    AssessHop(position, frame.PathWidth, prefix, sets, edges, advertiser, observer)
            ),
        ];
        return hops;
    }

    private static ILookup<(string From, string To), DirectedObservation> IndexDirectedObservations(
        ImmutableArray<Observation> observations,
        Func<string, CatalogueNode[]> candidates
    ) =>
        observations
            .SelectMany(o =>
                o.Prefix.Select(prefix =>
                        candidates(prefix) is [var only]
                            ? Option.Some(only.Key)
                            : Option<string>.None
                    )
                    .GetOrElse(() => Option.Some(o.ObserverKey))
                    .Where(to => o.FromKey != to)
                    .Select(to => new DirectedObservation(o, to))
                    .ToEnumerable()
            )
            .ToLookup(edge => (edge.Source.FromKey, edge.To));

    internal static PathAssessmentStatus GetStatus(ImmutableArray<PathHopAssessment> hops) =>
        hops.IsEmpty ? PathAssessmentStatus.Empty
        : hops[0].Outcome == PathHopOutcome.PolicyExcluded ? PathAssessmentStatus.PolicyExcluded
        : hops.All(h => h.Outcome == PathHopOutcome.Resolved) ? PathAssessmentStatus.Resolved
        : hops.Any(h => h.Outcome == PathHopOutcome.Resolved) ? PathAssessmentStatus.Partial
        : PathAssessmentStatus.Unresolved;

    private async Task<AssessmentKnowledge> LoadKnowledgeAsync(
        ReceptionPacket packet,
        MeshCorePacket frame,
        Option<string> advertiser,
        CancellationToken cancellationToken
    )
    {
        // A stored first hop may use a different width. Filter on the common first
        // byte, then resolve exact prefixes and collisions against the full catalogue.
        var pathBytes = Enumerable
            .Range(0, frame.PathCount)
            .Select(i => (int)frame.Path[i * frame.PathWidth])
            .Distinct()
            .ToArray();
        var advertiserKey = advertiser.Select(Convert.FromHexString).GetOrElse(Array.Empty<byte>);
        var targets = packet.HasRecordedAssociation
            ? pathBytes
                .Append((int)Convert.FromHexString(packet.ObserverKey)[0])
                .Distinct()
                .ToArray()
            : pathBytes;
        var contentId = packet.ContentId;
        var catalogue = database
            .MeshNodes.Where(n => n.Role == NodeRole.Repeater)
            .Select(n => new
            {
                IsCatalogue = true,
                Restricted = database.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey),
                Id = n.Id,
                Key = n.PublicKey,
                PacketId = (Guid?)null,
                ReceptionId = (Guid?)null,
                ContentId = (Guid?)null,
                ObserverKey = (byte[]?)null,
                Prefix = (byte[]?)null,
            });
        var admitted =
            from observation in database.NeighbourObservations
            from reception in database
                .MeshPacketReceptions.Where(r =>
                    r.PacketId == observation.SourcePacketId
                    && r.ObserverId == observation.ObserverId
                    && !r.FirstHopInvalidated
                    && r.Association != PacketAssociation.Unverified
                    && database.ReceptionPathAssessments.Any(a =>
                        a.ReceptionId == r.Id && a.AdmitsNeighbourEvidence
                    )
                )
                .OrderByDescending(r => r.Id == observation.SourceReceptionId)
                .ThenBy(r => r.Id)
                .Take(1)
            join source in database.MeshPackets on observation.SourcePacketId equals source.Id
            join node in database.MeshNodes on observation.AdvertiserNodeId equals node.Id
            join observer in database.Observers on observation.ObserverId equals observer.Id
            where
                source.ContentId != contentId
                && (
                    node.PublicKey == advertiserKey
                    || (node.Role == NodeRole.Repeater && pathBytes.Contains(node.PublicKey[0]))
                )
                && (
                    observation.FirstHopPrefix == null
                        ? targets.Contains(observer.PublicKey[0])
                        : observation.FirstHopPrefix!.Length >= policy.MinimumBytes
                            && targets.Contains(observation.FirstHopPrefix![0])
                )
            select new
            {
                IsCatalogue = false,
                Restricted = database.IdentityPolicies.Any(p =>
                    p.PublicKey == node.PublicKey || p.PublicKey == observer.PublicKey
                ),
                Id = observation.Id,
                Key = node.PublicKey,
                PacketId = (Guid?)observation.SourcePacketId,
                ReceptionId = (Guid?)reception.Id,
                ContentId = (Guid?)source.ContentId,
                ObserverKey = (byte[]?)observer.PublicKey,
                Prefix = observation.FirstHopPrefix,
            };
        var rows = await catalogue.Concat(admitted).ToArrayAsync(cancellationToken);
        return new(
            [
                .. rows.Where(r => r.IsCatalogue)
                    .Select(r => new CatalogueNode(
                        r.Id,
                        Convert.ToHexStringLower(r.Key),
                        r.Restricted
                    )),
            ],
            [
                .. rows.Where(r => !r.IsCatalogue)
                    .Select(r => new Observation(
                        r.Id,
                        r.PacketId!.Value,
                        r.ReceptionId!.Value,
                        r.ContentId!.Value,
                        Convert.ToHexStringLower(r.Key),
                        Convert.ToHexStringLower(r.ObserverKey!),
                        Option.FromNullable(r.Prefix).Select(Convert.ToHexStringLower),
                        r.Restricted
                    )),
            ]
        );
    }

    private async Task AttachPathAsync(
        ReceptionPacket packet,
        MeshCorePacket frame,
        ImmutableArray<string> prefixes,
        CancellationToken cancellationToken
    )
    {
        var steps = await database
            .PathSteps.Where(s => s.ContentId == packet.ContentId)
            .ToListAsync(cancellationToken);
        var existing = await database
            .PathHops.Where(h => h.PacketId == packet.PacketId)
            .ToListAsync(cancellationToken);
        Guid? parent = null;
        for (short position = 0; position < prefixes.Length; position++)
        {
            var bytes = Convert.FromHexString(prefixes[position]);
            var step = steps.SingleOrDefault(s =>
                s.ParentStepId == parent
                && s.Width == frame.PathWidth
                && s.Prefix.AsSpan().SequenceEqual(bytes)
            );
            if (step is null)
            {
                step = new PathStep
                {
                    Id = GuidV7.Create(clock),
                    ContentId = packet.ContentId,
                    ParentStepId = parent,
                    Position = position,
                    Width = (short)frame.PathWidth,
                    Prefix = bytes,
                };
                steps.Add(step);
                database.PathSteps.Add(step);
            }
            if (!existing.Any(h => h.Position == position))
            {
                database.PathHops.Add(
                    new PacketPathHop
                    {
                        Id = GuidV7.Create(clock),
                        PacketId = packet.PacketId,
                        Position = position,
                        PathStepId = step.Id,
                    }
                );
            }
            parent = step.Id;
        }
        var stored = await database.MeshPackets.SingleAsync(
            p => p.Id == packet.PacketId,
            cancellationToken
        );
        stored.LastPathStepId = parent;
    }

    private async Task StageObservationAsync(
        MeshPacketReception reception,
        MeshCorePacket frame,
        string advertiser,
        CancellationToken cancellationToken
    )
    {
        var key = Convert.FromHexString(advertiser);
        var advertiserId = await database
            .MeshNodes.Where(n => n.PublicKey == key)
            .Select(n => n.Id)
            .SingleAsync(cancellationToken);
        // Serialize admission with retirement of the previous hearing. If cleanup won,
        // this transaction must recreate the observation rather than just observe it.
        var retained = await database
            .NeighbourObservations.Where(o =>
                o.SourcePacketId == reception.PacketId && o.ObserverId == reception.ObserverId
            )
            .ExecuteUpdateAsync(
                set => set.SetProperty(o => o.SourceReceptionId, o => o.SourceReceptionId),
                cancellationToken
            );
        if (retained == 0)
        {
            database.NeighbourObservations.Add(
                new StoredNeighbourObservation
                {
                    Id = GuidV7.Create(clock),
                    SourcePacketId = reception.PacketId!.Value,
                    SourceReceptionId = reception.Id,
                    ObserverId = reception.ObserverId,
                    AdvertiserNodeId = advertiserId,
                    FirstHopPrefix =
                        frame.PathCount == 0
                            ? null
                            : frame.Path.AsSpan(..frame.PathWidth).ToArray(),
                    FirstHeardAt = reception.HeardAt,
                    LastHeardAt = reception.HeardAt,
                }
            );
        }
    }

    private static PathHopAssessment AssessHop(
        int position,
        int width,
        string prefix,
        CatalogueNode[][] sets,
        ILookup<(string From, string To), DirectedObservation> edges,
        Option<string> advertiser,
        Option<string> observer
    )
    {
        var previous =
            position == 0 ? advertiser
            : sets[position - 1] is [var prev] ? Option.Some(prev.Key)
            : Option<string>.None;
        var next =
            position + 1 == sets.Length ? observer
            : sets[position + 1] is [var following] ? Option.Some(following.Key)
            : Option<string>.None;
        var allowPrevious = position == 0 || sets[position - 1] is not [{ Restricted: true }];
        var allowNext =
            position + 1 == sets.Length || sets[position + 1] is not [{ Restricted: true }];
        // Restricted support can veto a tie-break, never earn positive credit. Removing
        // one of two independent witnesses must not promote a colliding key.
        var contenders = 0;
        var candidates = sets[position]
            .Select(candidate =>
            {
                var evidence = GetSupports(edges, previous, candidate.Key, next).ToArray();
                if (evidence.Length > 0)
                {
                    contenders++;
                }
                var supports = evidence
                    .Where(s =>
                        !candidate.Restricted
                        && !s.Restricted
                        && (
                            s.Support.Side == PathNeighbourSupportSide.Incoming
                                ? allowPrevious
                                : allowNext
                        )
                    )
                    .Select(s => s.Support)
                    .OrderBy(s => s.ObservationId)
                    .ThenBy(s => s.Side)
                    .ToImmutableArray();
                var reasons = new List<PathCandidateReason> { PathCandidateReason.PrefixMatch };
                if (sets[position].Length == 1)
                {
                    reasons.Add(PathCandidateReason.UniqueKnownPrefixMatch);
                }
                if (!supports.IsEmpty)
                {
                    reasons.Add(PathCandidateReason.NeighbourSupport);
                }
                return new PathCandidateAssessment(
                    candidate.Id,
                    candidate.Key,
                    supports.IsEmpty
                        ? PathCandidateConfidence.Weak
                        : PathCandidateConfidence.Strong,
                    false,
                    [.. reasons],
                    supports
                );
            })
            .ToArray();
        var resolved =
            contenders == 1 && candidates.Any(c => c.Confidence == PathCandidateConfidence.Strong);
        return new PathHopAssessment(
            position,
            width,
            prefix,
            candidates.Length == 0 ? PathHopOutcome.Unknown
                : resolved ? PathHopOutcome.Resolved
                : candidates.Length == 1 ? PathHopOutcome.Unresolved
                : PathHopOutcome.Ambiguous,
            [
                .. candidates.Select(c =>
                    c with
                    {
                        Selected = resolved && c.Confidence == PathCandidateConfidence.Strong,
                    }
                ),
            ]
        );
    }

    private static IEnumerable<(PathNeighbourSupport Support, bool Restricted)> GetSupports(
        ILookup<(string From, string To), DirectedObservation> edges,
        Option<string> previous,
        string candidate,
        Option<string> next
    )
    {
        foreach (var from in previous.ToEnumerable())
        {
            foreach (var edge in edges[(from, candidate)])
            {
                yield return (
                    CreateSupport(edge, PathNeighbourSupportSide.Incoming),
                    edge.Source.Restricted
                );
            }
        }
        foreach (var to in next.ToEnumerable())
        {
            foreach (var edge in edges[(candidate, to)])
            {
                yield return (
                    CreateSupport(edge, PathNeighbourSupportSide.Outgoing),
                    edge.Source.Restricted
                );
            }
        }
    }

    private static PathNeighbourSupport CreateSupport(
        DirectedObservation edge,
        PathNeighbourSupportSide side
    ) =>
        new(
            edge.Source.Id,
            edge.Source.PacketId,
            edge.Source.ReceptionId,
            edge.Source.ContentId,
            edge.Source.FromKey,
            edge.To,
            edge.Source.Prefix == Option<string>.None
                ? PathNeighbourSupportBasis.AdvertToObserver
                : PathNeighbourSupportBasis.AdvertToUniqueFirstForwarder,
            side
        );

    internal static Option<string> VerifiedAdvertiser(StoredPacketContent content) =>
        content.Type == PacketType.Advert
        && content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
        && content.SignatureVerification.Status == AdvertSignatureStatus.Verified
            ? Option.FromNullable(content.PayloadFacts?.PublicKey)
            : Option<string>.None;

    private record DirectedObservation(Observation Source, string To);

    private record ReceptionPacket(
        Guid PacketId,
        Guid ContentId,
        ImmutableArray<byte> RawPacket,
        string ObserverKey,
        bool HasRecordedAssociation
    );

    private record CatalogueNode(Guid Id, string Key, bool Restricted);

    private record Observation(
        Guid Id,
        Guid PacketId,
        Guid ReceptionId,
        Guid ContentId,
        string FromKey,
        string ObserverKey,
        Option<string> Prefix,
        bool Restricted
    );

    private record AssessmentKnowledge(
        ImmutableArray<CatalogueNode> Nodes,
        ImmutableArray<Observation> Observations
    );
}
