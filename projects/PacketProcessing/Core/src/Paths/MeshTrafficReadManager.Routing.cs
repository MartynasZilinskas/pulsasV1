using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class MeshTrafficReadManager
{
    private static async Task<Routing> ReadRoutingAsync(
        IQueryable<MeshPacketReception> receptions,
        CancellationToken cancellationToken
    )
    {
        var classified =
            from path in RecordedPath.Project(receptions)
            let p = path.Reception.Packet!
            select new
            {
                Route = (RouteType?)p.RouteType,
                Scope = p == null ? TrafficScopeKind.Unavailable
                : p.Scope != null && p.Scope.Name.StartsWith("#") ? TrafficScopeKind.Public
                : p.TransportCodes != null && (p.TransportCodes[0] != 0 || p.TransportCodes[1] != 0)
                    ? TrafficScopeKind.Unresolved
                : TrafficScopeKind.Unscoped,
                Length = path.Supported ? path.Length : null,
                Width = (int?)p.PathPrefixWidth,
                path.Trace,
            };
        var groups = await classified
            .GroupBy(row => new
            {
                row.Route,
                row.Scope,
                row.Length,
                row.Width,
                row.Trace,
            })
            .Select(g => new { g.Key, Count = g.LongCount() })
            .ToArrayAsync(cancellationToken);

        var paths =
            from row in groups
            let key = row.Key
            let kind = key.Length == null ? TrafficPathKind.Unknown
            : key.Trace ? TrafficPathKind.TraceProgress
            : key.Length == 0 ? TrafficPathKind.Empty
            : key.Route is RouteType.Flood or RouteType.TransportFlood
                ? TrafficPathKind.FloodHistory
            : TrafficPathKind.DirectRemainingRoute
            group row by new
            {
                kind,
                key.Length,
                Width = key.Length == null ? null : key.Width,
            } into g
            orderby g.Key.kind, g.Key.Length, g.Key.Width
            select new PathCount(
                g.Key.kind,
                Option.FromNullable(g.Key.Length),
                Option.FromNullable(g.Key.Width),
                g.Sum(r => r.Count)
            );
        return new(
            [
                .. groups
                    .GroupBy(r => r.Key.Route)
                    .OrderBy(g => g.Key)
                    .Select(g => new RouteCount(Option.FromNullable(g.Key), g.Sum(r => r.Count))),
            ],
            [
                .. groups
                    .GroupBy(r => r.Key.Scope)
                    .OrderBy(g => g.Key)
                    .Select(g => new ScopeCount(g.Key, g.Sum(r => r.Count))),
            ],
            [.. paths]
        );
    }
}
