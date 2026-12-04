using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public class ReceptionReadManager(IDbContextFactory<TrackingDbContext> dbFactory)
    : IReceptionReadManager,
        IReceptionBrowserManager,
        IReceptionLiveReadManager
{
    private const int MaximumAssessmentBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions AssessmentReadOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    internal static readonly Expression<Func<MeshPacketReception, ReadReceptionResult>> Reception =
        row =>
            new(
                row.Id,
                row.ArrivedAt,
                row.HeardAt,
                row.Signal.Rssi,
                row.Signal.Snr,
                row.PacketId,
                new ReceptionReadDetails(
                    new ObserverRow(
                        row.ObserverId,
                        row.Observer.PublicKey,
                        row.Observer.Name,
                        row.Observer.ModifiedAt,
                        row.Observer.LastOnlineAt
                    ),
                    new BrokerRow(row.BrokerId, BrokerLabel(row.Broker.Endpoint)),
                    new RegionRow(
                        row.Region.Id,
                        row.RegionCode,
                        row.Region.Name,
                        row.Region.CountryCode
                    ),
                    row.Packet == null
                        ? null
                        : new PacketRow(
                            row.Packet.Id,
                            row.Packet.ShortHash,
                            row.Packet.PacketHash,
                            row.Packet.Type,
                            row.Packet.RouteType,
                            row.Packet.PathPrefixWidth,
                            row.Packet.PathPrefixes,
                            row.Packet.Content.PayloadVersion,
                            row.Packet.Content.PayloadFacts,
                            ReadSignature(row.Packet.Content.SignatureVerification.Status),
                            row.Packet.Content.ChatMessage != null
                            && row.Packet.Content.ChatMessage.Channel.Public
                            && row.Packet.Content.ChatMessage.Channel.Active
                                ? row.Packet.Content.ChatMessageId
                                : null,
                            row.Packet.ContentId,
                            null,
                            row.Packet.TransportCodes,
                            row.Packet.Scope != null ? row.Packet.Scope.Name : null
                        )
                )
            );

    internal static PacketSignatureStatus ReadSignature(AdvertSignatureStatus value) =>
        value switch
        {
            AdvertSignatureStatus.NotChecked => PacketSignatureStatus.NotChecked,
            AdvertSignatureStatus.Malformed => PacketSignatureStatus.Malformed,
            AdvertSignatureStatus.InvalidSignature => PacketSignatureStatus.InvalidSignature,
            AdvertSignatureStatus.Verified => PacketSignatureStatus.Verified,
            _ => throw new InvalidOperationException("Unexpected stored signature status."),
        };

    private static string BrokerLabel(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Authority
            : "Broker";

    public async Task<ImmutableArray<ReadReceptionResult>> ReadReceptionsByIdAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        return
        [
            .. await db
                .MeshPacketReceptions.Where(row => keys.Contains(row.Id))
                .Select(Reception)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ReceptionHistoryPage> ReadReceptionsAsync(
        ReceptionFilter filter,
        int limit,
        Position? boundary,
        bool backward,
        Guid? aroundReceptionId,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = ApplyFilter(db.MeshPacketReceptions.AsNoTracking(), filter);
        if (aroundReceptionId is { } anchor)
        {
            boundary = await query
                .Where(row => row.Id == anchor)
                .Select(row => new Position(row.ArrivedAt, row.Id))
                .SingleOrDefaultAsync(cancellationToken);
        }
        var page = SeekReceptions(query, boundary, backward, aroundReceptionId.HasValue);
        var rows = await page.Take(limit).Select(Reception).ToArrayAsync(cancellationToken);
        // first/after is also used by existing forward-only clients. Do not probe its opposite side.
        var opposite =
            rows.Length != 0
            && (backward || aroundReceptionId.HasValue)
            && boundary is { } position
            && await SeekReceptions(query, position, !backward, !aroundReceptionId.HasValue)
                .AnyAsync(cancellationToken);
        return new([.. rows], opposite);
    }

    // Fetch nearest newer rows first; the connection reverses the trimmed result for display.
    internal static IOrderedQueryable<MeshPacketReception> SeekReceptions(
        IQueryable<MeshPacketReception> query,
        Position? boundary,
        bool newer,
        bool inclusive
    )
    {
        if (boundary is { } position)
        {
            query = (newer, inclusive) switch
            {
                (true, true) => query.Where(row =>
                    EF.Functions.GreaterThanOrEqual(
                        ValueTuple.Create(row.ArrivedAt, row.Id),
                        ValueTuple.Create(position.Time, position.Id)
                    )
                ),
                (true, false) => query.Where(row =>
                    EF.Functions.GreaterThan(
                        ValueTuple.Create(row.ArrivedAt, row.Id),
                        ValueTuple.Create(position.Time, position.Id)
                    )
                ),
                (false, true) => query.Where(row =>
                    EF.Functions.LessThanOrEqual(
                        ValueTuple.Create(row.ArrivedAt, row.Id),
                        ValueTuple.Create(position.Time, position.Id)
                    )
                ),
                _ => query.Where(row =>
                    EF.Functions.LessThan(
                        ValueTuple.Create(row.ArrivedAt, row.Id),
                        ValueTuple.Create(position.Time, position.Id)
                    )
                ),
            };
        }
        return newer
            ? query.OrderBy(row => row.ArrivedAt).ThenBy(row => row.Id)
            : query.OrderByDescending(row => row.ArrivedAt).ThenByDescending(row => row.Id);
    }

    public async Task<ReadReceptionResult?> ReadMatchingReceptionAsync(
        Guid id,
        ReceptionFilter filter,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await ApplyFilter(
                db.MeshPacketReceptions.AsNoTracking().Where(row => row.Id == id),
                filter
            )
            .Select(Reception)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static IQueryable<MeshPacketReception> ApplyFilter(
        IQueryable<MeshPacketReception> rows,
        ReceptionFilter filter
    ) =>
        ReceptionPredicates.Apply(
            rows,
            filter.ObserverIds,
            filter.RegionCodes,
            filter.PacketTypes,
            filter.ArrivedFrom,
            filter.ArrivedTo
        );

    public async Task<ImmutableArray<ObserverRow>> ReadObserversAsync(
        string? name,
        Instant? onlineAfter,
        bool? online,
        int limit,
        Position? after,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Observers.AsNoTracking();
        if (name is not null)
        {
            var term = name.ToLowerInvariant();
            query = query.Where(row => row.Name != null && row.Name.ToLower().Contains(term));
        }
        if (online is { } isOnline && onlineAfter is { } cutoff)
        {
            query = query.Where(row =>
                (row.LastOnlineAt != null && row.LastOnlineAt > cutoff) == isOnline
            );
        }
        if (after is not null)
        {
            query = query.Where(row =>
                EF.Functions.LessThan(
                    ValueTuple.Create(row.ModifiedAt, row.Id),
                    ValueTuple.Create(after.Time, after.Id)
                )
            );
        }
        return
        [
            .. await query
                .OrderByDescending(row => row.ModifiedAt)
                .ThenByDescending(row => row.Id)
                .Take(limit)
                .Select(row => new ObserverRow(
                    row.Id,
                    row.PublicKey,
                    row.Name,
                    row.ModifiedAt,
                    row.LastOnlineAt
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<RegionRow>> ReadRegionsAsync(
        int limit,
        string? afterCode,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Regions.AsNoTracking();
        if (afterCode is not null)
        {
            query = query.Where(row => string.Compare(row.Code, afterCode) > 0);
        }
        return
        [
            .. await query
                .OrderBy(row => row.Code)
                .Take(limit)
                .Select(row => new RegionRow(row.Id, row.Code, row.Name, row.CountryCode))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<string?> ReadRegionCodeAsync(
        Guid regionId,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db
            .Regions.Where(row => row.Id == regionId)
            .Select(row => row.Code)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<ImmutableArray<HistogramCount>> ReadHistogramAsync(
        ReceptionFilter filter,
        Instant from,
        Instant to,
        long intervalSeconds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var width = Duration.FromSeconds(intervalSeconds);
        var query = ReceptionPredicates.Apply(
            db.MeshPacketReceptions,
            filter.ObserverIds,
            filter.RegionCodes,
            filter.PacketTypes,
            from,
            to
        );
        return
        [
            .. await query
                .GroupBy(row => new
                {
                    Bucket = ArrivalBuckets.Bin(width, row.ArrivedAt, NodaConstants.UnixEpoch),
                    Type = (PacketType?)row.Packet!.Type,
                })
                .Select(group => new HistogramCount(
                    group.Key.Bucket,
                    (short?)group.Key.Type,
                    group.LongCount()
                ))
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<Dictionary<Guid, ReadPathAssessmentOutcome>> ReadPathAssessmentsAsync(
        IReadOnlyList<Guid> receptionIds,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = receptionIds.ToArray();
        // Bound the JSONB transfer without treating an oversized row as missing.
        return await db
            .ReceptionPathAssessments.Where(row => keys.Contains(row.ReceptionId))
            .Select(row => new
            {
                row.ReceptionId,
                row.AssessedAt,
                row.PolicyVersion,
                Result = AssessmentSnapshotText.FromJsonb(row.Result),
            })
            .Select(row => new StoredAssessment(
                row.ReceptionId,
                row.AssessedAt,
                row.PolicyVersion,
                AssessmentSnapshotText.ByteLength(row.Result) <= MaximumAssessmentBytes
                    ? row.Result
                    : null
            ))
            .ToDictionaryAsync(row => row.ReceptionId, ReadAssessment, cancellationToken);
    }

    private static ReadPathAssessmentOutcome ReadAssessment(StoredAssessment stored)
    {
        if (stored.Result is not { } json)
        {
            return new(
                Either<ReadPathAssessmentError, ReadPathAssessmentResult>.Left(
                    new ReadPathAssessmentError.SnapshotTooLarge()
                )
            );
        }

        try
        {
            var assessment = JsonSerializer.Deserialize<PathAssessmentResult>(
                json,
                AssessmentReadOptions
            ) ?? throw new JsonException("The stored assessment has no result.");
            return new(
                new ReadPathAssessmentResult(stored.AssessedAt, stored.PolicyVersion, assessment)
            );
        }
        catch (JsonException error)
        {
            // A bad snapshot fails its field, not every reception in the same batch.
            return new(
                Either<ReadPathAssessmentError, ReadPathAssessmentResult>.Left(
                    new ReadPathAssessmentError.InvalidSnapshot(error)
                )
            );
        }
    }

    private record StoredAssessment(
        Guid ReceptionId,
        Instant AssessedAt,
        string PolicyVersion,
        string? Result
    );
}
