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
    internal static IQueryable<ResolvedHop> Active(TrackingDbContext db, HopPrefixPolicy policy) =>
        db.ResolvedHops.Where(h =>
            h.Width >= policy.MinimumBytes && !db.RestrictedNodes.Any(n => n.Id == h.NodeId)
        );

    private static IQueryable<Hop> Details(TrackingDbContext db, IQueryable<ResolvedHop> hops) =>
        from h in hops
        join r in db.EligibleReceptions on h.ReceptionId equals r.Id
        orderby h.ReceptionId, h.Position
        select new Hop(
            h.NodeId,
            h.ReceptionId,
            h.Position,
            h.Width,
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
        var matches = Active(db, policy)
            .Where(h =>
                h.NodeId == input.NodeId && db.EligibleReceptions.Any(r => r.Id == h.ReceptionId)
            );
        var page = input.After.Match(
            none: () => matches,
            some: after =>
                matches.Where(h =>
                    h.ReceptionId.CompareTo(after.ReceptionId) > 0
                    || (h.ReceptionId == after.ReceptionId && h.Position > after.Position)
                )
        );
        return
        [
            .. await Details(
                    db,
                    page.OrderBy(h => h.ReceptionId).ThenBy(h => h.Position).Take(input.Limit)
                )
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<Option<ReceptionHops>> ReadReceptionAsync(
        ByReception input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var matches = Active(db, policy);
        var row = await db
            .ReceptionPathAssessments.Where(a =>
                a.ReceptionId == input.ReceptionId
                && db.RetainedReceptions.Any(r => r.Id == a.ReceptionId)
            )
            .Select(a => new
            {
                a.HopsProjected,
                Hops = (
                    from h in matches
                    where h.ReceptionId == a.ReceptionId
                    join r in db.EligibleReceptions on h.ReceptionId equals r.Id
                    orderby h.Position
                    select new Hop(
                        h.NodeId,
                        h.ReceptionId,
                        h.Position,
                        h.Width,
                        r.PacketId!.Value,
                        r.Packet!.ContentId
                    )
                ).ToArray(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return Option
            .FromNullable(row)
            .Select(r => new ReceptionHops(r.HopsProjected, [.. r.Hops]));
    }
}
