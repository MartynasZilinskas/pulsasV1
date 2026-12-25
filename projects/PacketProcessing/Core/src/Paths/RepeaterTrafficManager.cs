using System.Collections.Immutable;
using System.Data;
using System.Linq.Expressions;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IRepeaterTrafficManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public class RepeaterTrafficManager(
    IDbContextFactory<TrackingDbContext> factory,
    HopPrefixPolicy policy
) : IRepeaterTrafficManager
{
    // Same public scope boundary as MeshPacket: never group by a private name.
    private static IQueryable<Scoped> Floods(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> rows
    ) =>
        from r in rows
        join p in db.MeshPackets on r.PacketId equals p.Id
        where
            p.Type != PacketType.Trace
            && (p.RouteType == RouteType.Flood || p.RouteType == RouteType.TransportFlood)
        join scope in db.TransportScopes on p.ScopeId equals scope.Id into known
        from scope in known.DefaultIfEmpty()
        let name = scope != null && scope.Name.StartsWith("#") ? scope.Name : null
        select new Scoped
        {
            Reception = r,
            Packet = p,
            Name = name,
            Code =
                name == null && p.TransportCodes != null
                    ? (int)p.TransportCodes![0] * 256 + p.TransportCodes![1]
                    : 0,
        };

    private class Scoped
    {
        public required MeshPacketReception Reception { get; init; }
        public required MeshPacket Packet { get; init; }
        public string? Name { get; init; }
        public int Code { get; init; }
    }

    internal static IQueryable<MeshPacketReception> Forwarded(
        TrackingDbContext db,
        HopPrefixPolicy policy,
        IQueryable<MeshPacketReception> rows,
        ForwardingFilter filter
    )
    {
        var hops = ResolvedHopManager.Unrestricted(db).Where(h => h.NodeId == filter.NodeId);
        var selected = Floods(db, rows)
            .Where(s =>
                s.Packet.PathPrefixWidth >= policy.MinimumBytes
                && hops.Any(h => h.ReceptionId == s.Reception.Id)
                && db.EligibleReceptions.Any(r => r.Id == s.Reception.Id)
            );
        selected = filter.Kind switch
        {
            ForwardingKind.NonAdvert => selected.Where(s => s.Packet.Type != PacketType.Advert),
            ForwardingKind.Advert => selected.Where(s => s.Packet.Type == PacketType.Advert),
            _ => selected,
        };
        if (filter.ScopeKey is not { } key)
        {
            return selected.Select(s => s.Reception);
        }
        if (key.StartsWith('#'))
        {
            return selected.Where(s => s.Name == key).Select(s => s.Reception);
        }
        if (key == "unscoped")
        {
            return selected.Where(s => s.Name == null && s.Code == 0).Select(s => s.Reception);
        }
        var code = Convert.FromHexString(key.AsSpan(5));
        var high = code[0];
        var low = code[1];
        return selected
            .Where(s =>
                s.Name == null
                && s.Packet.TransportCodes != null
                && s.Packet.TransportCodes[0] == high
                && s.Packet.TransportCodes[1] == low
            )
            .Select(s => s.Reception);
    }

    public async Task<Option<Traffic>> ReadAsync(
        Selection input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var snapshot = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        if (!await db.MeshNodes.AnyAsync(n => n.Id == input.NodeId, cancellationToken))
        {
            return Option<Traffic>.None;
        }
        var arrivals = ReceptionPredicates.Apply(
            db.EligibleReceptions,
            [],
            [],
            [],
            input.From,
            input.To
        );
        var rows =
            from s in Floods(db, arrivals)
            let r = s.Reception
            let p = s.Packet
            join h in ResolvedHopManager.Unrestricted(db)
                on new { Id = r.Id, Enabled = p.PathPrefixWidth >= policy.MinimumBytes } equals new
                {
                    Id = h.ReceptionId,
                    Enabled = true,
                }
                into history
            from h in history.DefaultIfEmpty()
            select new Appearance
            {
                Id = r.Id,
                Time = r.ArrivedAt,
                ObserverId = r.ObserverId,
                Region = r.RegionCode,
                Scope = s.Name,
                Code = s.Code,
                PacketId = p.Id,
                ContentId = p.ContentId,
                Advert = p.Type == PacketType.Advert,
                Credited = h.NodeId == input.NodeId,
                Covered = h != null,
                Position = (int?)h.Position,
                // Legacy packets may not have PathPrefixes. The low six bits are the wire count.
                Length =
                    (
                        p.RouteType == RouteType.TransportFlood
                            ? (int)p.RawPacket[5]
                            : (int)p.RawPacket[1]
                    ) & 63,
            };
        var network = await AggregateAsync(
            rows,
            _ => new Key { Name = "network" },
            cancellationToken
        );
        var regions = await AggregateAsync(
            rows,
            r => new Key { Name = r.Region },
            cancellationToken
        );
        var scopes = await AggregateAsync(
            rows,
            r => new Key { Name = r.Scope, Code = r.Code },
            cancellationToken
        );
        await snapshot.CommitAsync(cancellationToken);
        return new Traffic(
            network.SingleOrDefault()
                ?? new Slice(
                    "network",
                    Option<Instant>.None,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0
                ),
            regions,
            scopes
        );
    }

    private class Appearance
    {
        public Guid Id { get; init; }
        public Instant Time { get; init; }
        public Guid ObserverId { get; init; }
        public required string Region { get; init; }
        public string? Scope { get; init; }
        public int Code { get; init; }
        public Guid PacketId { get; init; }
        public Guid ContentId { get; init; }
        public bool Advert { get; init; }
        public bool Credited { get; init; }
        public bool Covered { get; init; }
        public int? Position { get; init; }
        public int Length { get; init; }
    }

    private class Key
    {
        public string? Name { get; init; }
        public int Code { get; init; }
    }

    private static async Task<ImmutableArray<Slice>> AggregateAsync(
        IQueryable<Appearance> rows,
        Expression<Func<Appearance, Key>> dimension,
        CancellationToken cancellationToken
    )
    {
        // Deduplicate within each population, not across buckets. Only position counts
        // intentionally count the same repeater twice on a looping path.
        var counts = await rows.GroupBy(dimension)
            .Select(g => new
            {
                g.Key,
                Last = g.Max(r => r.Credited ? (Instant?)r.Time : null),
                Payloads = g.Where(r => r.Credited).Select(r => r.ContentId).Distinct().LongCount(),
                Packets = g.Where(r => r.Credited).Select(r => r.PacketId).Distinct().LongCount(),
                Receptions = g.Where(r => r.Credited).Select(r => r.Id).Distinct().LongCount(),
                AdvertPayloads = g.Where(r => r.Credited && r.Advert)
                    .Select(r => r.ContentId)
                    .Distinct()
                    .LongCount(),
                AdvertPackets = g.Where(r => r.Credited && r.Advert)
                    .Select(r => r.PacketId)
                    .Distinct()
                    .LongCount(),
                AdvertReceptions = g.Where(r => r.Credited && r.Advert)
                    .Select(r => r.Id)
                    .Distinct()
                    .LongCount(),
                Observers = g.Where(r => r.Credited)
                    .Select(r => r.ObserverId)
                    .Distinct()
                    .LongCount(),
                First = g.LongCount(r => r.Credited && r.Position == 0),
                Intermediate = g.LongCount(r =>
                    r.Credited && r.Position > 0 && r.Position < r.Length - 1
                ),
                Final = g.LongCount(r => r.Credited && r.Position == r.Length - 1),
                Attributed = g.Where(r => !r.Advert && r.Credited)
                    .Select(r => r.ContentId)
                    .Distinct()
                    .LongCount(),
                Total = g.Where(r => !r.Advert).Select(r => r.ContentId).Distinct().LongCount(),
                Covered = g.Where(r => !r.Advert && r.Covered)
                    .Select(r => r.ContentId)
                    .Distinct()
                    .LongCount(),
            })
            .ToArrayAsync(cancellationToken);
        return
        [
            .. counts
                .Select(c => new Slice(
                    c.Key.Name ?? (c.Key.Code == 0 ? "unscoped" : $"code:{c.Key.Code:X4}"),
                    Option.FromNullable(c.Last),
                    c.Payloads,
                    c.Packets,
                    c.Receptions,
                    c.AdvertPayloads,
                    c.AdvertPackets,
                    c.AdvertReceptions,
                    c.Observers,
                    c.First,
                    c.Intermediate,
                    c.Final,
                    c.Attributed,
                    c.Total,
                    c.Covered
                ))
                .OrderBy(s => s.Key, StringComparer.Ordinal),
        ];
    }
}
