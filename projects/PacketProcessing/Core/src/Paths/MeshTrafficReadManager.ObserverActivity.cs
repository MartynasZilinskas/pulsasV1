using System.Data;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Pulsas.Persistence;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshTrafficReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public partial class MeshTrafficReadManager
{
    public async Task<Option<ObserverActivity>> ReadObserverActivityAsync(
        ObserverActivityInput input,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken
        );
        var receptions = FilterReceptions(
            db.MeshPacketReceptions,
            new(input.From, input.To, [input.ObserverId], input.RegionCodes, input.PacketTypes)
        );
        var totals = await receptions
            .Select(row => new
            {
                row.ArrivedAt,
                row.PacketId,
                ContentId = (Guid?)row.Packet!.ContentId,
                Snr = row.Signal.Snr > double.NegativeInfinity
                && row.Signal.Snr < double.PositiveInfinity
                    ? Convert.ToDecimal(row.Signal.Snr!.Value.ToString())
                    : (decimal?)null,
                row.Signal.Rssi,
            })
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Receptions = group.LongCount(),
                Packets = group
                    .Where(row => row.PacketId != null)
                    .Select(row => row.PacketId)
                    .Distinct()
                    .LongCount(),
                Payloads = group
                    .Where(row => row.ContentId != null)
                    .Select(row => row.ContentId)
                    .Distinct()
                    .LongCount(),
                First = group.Min(row => row.ArrivedAt),
                Last = group.Max(row => row.ArrivedAt),
                SnrCount = group.LongCount(row => row.Snr != null),
                SnrAverage = group.Average(row => row.Snr)!.Value.ToString(),
                RssiCount = group.LongCount(row => row.Rssi != null),
                RssiAverage = group.Average(row => row.Rssi),
            })
            .SingleOrDefaultAsync(cancellationToken);

        // A matching reception already proves the observer exists. Otherwise distinguish an
        // unknown identity from a known observer with no matches in this snapshot.
        if (
            totals is null
            && !await db.Observers.AnyAsync(row => row.Id == input.ObserverId, cancellationToken)
        )
        {
            return Option<ObserverActivity>.None;
        }

        var types = totals is null
            ? []
            : await ReadPacketTypeCountsAsync(receptions, cancellationToken);
        var buckets = totals is null
            ? []
            : await ReadBucketsAsync(receptions, input.BucketWidth, cancellationToken);
        var direct =
            totals is not null && input.IncludeDirectHearings
                ? await ReadDirectAsync(db, receptions, cancellationToken)
                : new DirectHearings(0, 0, default);
        await transaction.CommitAsync(cancellationToken);
        return Option.Some(
            new ObserverActivity(
                totals?.Receptions ?? 0,
                totals?.Packets ?? 0,
                totals?.Payloads ?? 0,
                Option.FromNullable(totals?.First),
                Option.FromNullable(totals?.Last),
                ReadSnrMean(totals?.SnrCount ?? 0, totals?.SnrAverage),
                new(totals?.RssiCount ?? 0, Option.FromNullable(totals?.RssiAverage)),
                [
                    .. types.Select(row => new PacketTypeCount(
                        Option.FromNullable(row.Type),
                        row.Count
                    )),
                ],
                buckets,
                direct
            )
        );
    }

    private static async Task<DirectHearings> ReadDirectAsync(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> receptions,
        CancellationToken cancellationToken
    )
    {
        // A stored observation may predate this window. Check admission per hearing.
        var direct =
            from r in receptions
            join o in db.NeighbourObservations
                on new { r.PacketId, r.ObserverId } equals new
                {
                    PacketId = (Guid?)o.SourcePacketId,
                    o.ObserverId,
                }
            join assessment in db.ReceptionPathAssessments on r.Id equals assessment.ReceptionId
            join advertiser in db.MeshNodes on o.AdvertiserNodeId equals advertiser.Id
            where
                o.FirstHopPrefix == null
                && assessment.AdmitsNeighbourEvidence
                && r.Association != PacketAssociation.Unverified
                && advertiser.PublicKey != r.Observer.PublicKey
            select new { o.AdvertiserNodeId, r.ArrivedAt };
        var counts = await direct
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Receptions = g.LongCount(),
                Advertisers = g.Select(x => x.AdvertiserNodeId).Distinct().LongCount(),
                Last = g.Max(x => x.ArrivedAt),
            })
            .SingleOrDefaultAsync(cancellationToken);
        return new(
            counts?.Receptions ?? 0,
            counts?.Advertisers ?? 0,
            Option.FromNullable(counts?.Last)
        );
    }
}
