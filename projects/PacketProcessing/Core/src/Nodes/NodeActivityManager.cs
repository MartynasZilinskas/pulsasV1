using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Nodes.INodeActivityManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Nodes;

public class NodeActivityManager(
    IDbContextFactory<TrackingDbContext> database,
    HopPrefixPolicy policy
) : INodeActivityManager
{
    private static IQueryable<MeshPacketReception> Adverts(TrackingDbContext db) =>
        db.EligibleReceptions.Where(row =>
            row.Packet != null
            && row.Packet.Content.Type == PacketType.Advert
            && row.Packet.Content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
            && row.Packet.Content.SignatureVerification.Status == AdvertSignatureStatus.Verified
            && row.Packet.Content.VerifiedAdvertKey != null
        );

    public async Task<ImmutableArray<LastReception>> ReadLastReceptionsAsync(
        IReadOnlyList<string> publicKeys,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var keys = publicKeys.ToArray();
        return
        [
            .. await Adverts(db)
                .Where(r => keys.Contains(r.Packet!.Content.VerifiedAdvertKey!))
                .GroupBy(r => r.Packet!.Content.VerifiedAdvertKey!)
                .Select(g => new LastReception(g.Key, g.Max(r => r.ArrivedAt)))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<ReadReceptionResult>> ReadAdvertReceptionsAsync(
        Guid id,
        int limit,
        Position? after,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var key = await db
            .MeshNodes.Where(n => n.Id == id)
            .Select(n => n.PublicKey)
            .SingleOrDefaultAsync(cancellationToken);
        if (key is null)
        {
            return [];
        }
        var hex = Convert.ToHexStringLower(key);
        var rows = Adverts(db).Where(r => r.Packet!.Content.VerifiedAdvertKey == hex);
        return
        [
            .. await ReceptionReadManager
                .SeekReceptions(rows, after, false, false)
                .Take(limit)
                .Select(ReceptionReadManager.Reception)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<Activity>> ReadActivityAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var requested = ids.ToArray();
        var nodes = await db
            .MeshNodes.Where(n => requested.Contains(n.Id))
            .Select(n => new
            {
                n.Id,
                n.PublicKey,
                n.Role,
                n.AdvertMetadataTimestamp,
                RegionCode = n.LocationRegion == null ? null : n.LocationRegion.Code,
            })
            .ToArrayAsync(cancellationToken);
        if (nodes.Length == 0)
        {
            return [];
        }
        var keys = nodes.Select(n => Convert.ToHexStringLower(n.PublicKey)).ToArray();
        var regions = await Adverts(db)
            .Where(r => keys.Contains(r.Packet!.Content.VerifiedAdvertKey!))
            .GroupBy(r => new { r.Packet!.Content.VerifiedAdvertKey, r.RegionCode })
            .Select(g => new
            {
                g.Key.VerifiedAdvertKey,
                g.Key.RegionCode,
                First = g.Min(r => r.ArrivedAt),
                Last = g.Max(r => r.ArrivedAt),
            })
            .ToArrayAsync(cancellationToken);
        var incomingPrefixes = nodes
            .Where(n => n.Role == NodeRole.Repeater)
            .SelectMany(n => Prefixes(n.PublicKey))
            .ToArray();
        var links = await ReadLinksAsync(db, requested, incomingPrefixes, cancellationToken);
        return
        [
            .. nodes.Select(node =>
            {
                var hex = Convert.ToHexStringLower(node.PublicKey);
                var heard = regions
                    .Where(r => r.VerifiedAdvertKey == hex)
                    .OrderByDescending(r => r.Last)
                    .ThenBy(r => r.RegionCode, StringComparer.Ordinal)
                    .ToArray();
                var neighbors = links
                    .Where(link => link.From == node.Id || link.To == node.Id)
                    .GroupBy(link => link.From == node.Id ? link.To : link.From)
                    .Select(g => new Neighbor(
                        g.Key,
                        g.Where(l => l.From == node.Id).Sum(l => l.Count),
                        g.Where(l => l.To == node.Id).Sum(l => l.Count)
                    ))
                    .OrderByDescending(n => n.Outgoing + n.Incoming)
                    .ThenBy(n => n.Id)
                    .Take(3);
                return new Activity(
                    node.Id,
                    node.RegionCode,
                    heard.Min(r => (Instant?)r.First),
                    heard.FirstOrDefault()?.Last,
                    node.AdvertMetadataTimestamp is { } time
                        ? Instant.FromUnixTimeSeconds(time)
                        : null,
                    [.. heard.Select(r => new RegionActivity(r.RegionCode, r.Last))],
                    [.. neighbors]
                );
            }),
        ];
    }

    private record Link(Guid From, Guid To, int Count);

    private IEnumerable<byte[]> Prefixes(byte[] key)
    {
        for (var width = policy.MinimumBytes; width <= 3; width++)
        {
            yield return key[..width];
        }
    }

    private async Task<List<Link>> ReadLinksAsync(
        TrackingDbContext db,
        Guid[] ids,
        byte[][] incomingPrefixes,
        CancellationToken cancellationToken
    )
    {
        var admitted = db.NeighbourObservations.Where(o =>
            !db.RestrictedNodes.Any(n => n.Id == o.AdvertiserNodeId)
            && db.EligibleReceptions.Any(r =>
                r.PacketId == o.SourcePacketId
                && r.ObserverId == o.ObserverId
                && !r.FirstHopInvalidated
                && r.Association != PacketAssociation.Unverified
                && db.ReceptionPathAssessments.Any(a =>
                    a.ReceptionId == r.Id && a.AdmitsNeighbourEvidence
                )
            )
        );
        var direct =
            from observation in admitted
            join observer in db.Observers on observation.ObserverId equals observer.Id
            join receiver in db.MeshNodes on observer.PublicKey equals receiver.PublicKey
            where
                observation.FirstHopPrefix == null
                && observation.AdvertiserNodeId != receiver.Id
                && (ids.Contains(observation.AdvertiserNodeId) || ids.Contains(receiver.Id))
            group observation by new
            {
                From = observation.AdvertiserNodeId,
                To = receiver.Id,
            } into g
            select new Link(g.Key.From, g.Key.To, g.Count());
        var links = await direct.ToListAsync(cancellationToken);
        var forwarded = await admitted
            .Where(o =>
                o.FirstHopPrefix != null
                && o.FirstHopPrefix.Length >= policy.MinimumBytes
                && (ids.Contains(o.AdvertiserNodeId) || incomingPrefixes.Contains(o.FirstHopPrefix))
            )
            .GroupBy(o => new { o.AdvertiserNodeId, o.FirstHopPrefix })
            .Select(g => new
            {
                From = g.Key.AdvertiserNodeId,
                Prefix = g.Key.FirstHopPrefix!,
                Count = g.Count(),
            })
            .ToArrayAsync(cancellationToken);
        if (forwarded.Length == 0)
        {
            return links;
        }

        // Resolve against the current repeater catalogue: newly discovered collisions invalidate a hop.
        var firstBytes = forwarded.Select(f => (int)f.Prefix[0]).Distinct().ToArray();
        var repeaters = await db
            .MeshNodes.Where(n =>
                n.Role == NodeRole.Repeater && firstBytes.Contains(n.PublicKey[0])
            )
            .Select(n => new
            {
                n.Id,
                n.PublicKey,
                Restricted = db.IdentityPolicies.Any(p => p.PublicKey == n.PublicKey),
            })
            .ToArrayAsync(cancellationToken);
        var matches = repeaters
            .SelectMany(n =>
                Prefixes(n.PublicKey)
                    .Select(p => (Prefix: Convert.ToHexString(p), n.Id, n.Restricted))
            )
            .ToLookup(match => match.Prefix);
        foreach (var hop in forwarded)
        {
            var candidates = matches[Convert.ToHexString(hop.Prefix)];
            if (
                candidates.Count() == 1
                && !candidates.First().Restricted
                && candidates.First().Id != hop.From
            )
            {
                links.Add(new Link(hop.From, candidates.First().Id, hop.Count));
            }
        }
        return links;
    }
}
