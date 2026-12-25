using System.Collections.Immutable;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IResolvedHopManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public class ResolvedHopManager(
    IDbContextFactory<TrackingDbContext> factory,
    HopPrefixPolicy policy
) : IResolvedHopManager
{
    internal static IQueryable<ResolvedHop> Unrestricted(TrackingDbContext db) =>
        db.ResolvedHops.Where(h => !db.RestrictedNodes.Any(n => n.Id == h.NodeId));

    private IQueryable<Hop> Details(TrackingDbContext db, IQueryable<ResolvedHop> hops) =>
        from h in hops
        join r in db.EligibleReceptions on h.ReceptionId equals r.Id
        where r.Packet!.PathPrefixWidth >= policy.MinimumBytes
        orderby h.ReceptionId, h.Position
        select new Hop(
            h.NodeId,
            h.ReceptionId,
            h.Position,
            r.Packet!.PathPrefixWidth,
            r.PacketId!.Value,
            r.Packet!.ContentId
        );

    public async Task<ImmutableArray<Hop>> ReadRepeaterAsync(
        ByRepeater input,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(input.Limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(input.Limit, 500);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var matches = Unrestricted(db).Where(h => h.NodeId == input.NodeId);
        var page = input.After.Match(
            none: () => matches,
            some: after =>
                matches.Where(h =>
                    h.ReceptionId.CompareTo(after.ReceptionId) > 0
                    || (h.ReceptionId == after.ReceptionId && h.Position > after.Position)
                )
        );
        return [.. await Details(db, page).Take(input.Limit).ToArrayAsync(cancellationToken)];
    }

    public async Task<Option<ReceptionHops>> ReadReceptionAsync(
        ByReception input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var matches = Unrestricted(db);
        var row = await db
            .ReceptionPathAssessments.Where(a =>
                a.ReceptionId == input.ReceptionId
                && db.RetainedReceptions.Any(r => r.Id == a.ReceptionId)
            )
            .Select(a => new
            {
                Hops = (
                    from h in matches
                    where h.ReceptionId == a.ReceptionId
                    join r in db.EligibleReceptions on h.ReceptionId equals r.Id
                    where r.Packet!.PathPrefixWidth >= policy.MinimumBytes
                    orderby h.Position
                    select new Hop(
                        h.NodeId,
                        h.ReceptionId,
                        h.Position,
                        r.Packet!.PathPrefixWidth,
                        r.PacketId!.Value,
                        r.Packet.ContentId
                    )
                ).ToArray(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return Option.FromNullable(row).Select(r => new ReceptionHops(true, [.. r.Hops]));
    }
}
