using System.Collections.Immutable;
using System.Data;
using System.Linq.Expressions;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Core.Paths;

public class ReceptionReadManager(
    IDbContextFactory<TrackingDbContext> dbFactory,
    HopPrefixPolicy policy
) : IReceptionReadManager, IReceptionBrowserManager, IReceptionLiveReadManager
{
    internal const int MaximumAssessmentBytes = 4 * 1024 * 1024;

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
                        row.Observer.LastOnlineAt,
                        row.Observer.LastStatusAt,
                        row.Observer.OnlineSince,
                        row.Observer.StatusRegionCode,
                        row.Observer.FirmwareVersion,
                        row.Observer.HardwareModel,
                        row.Observer.ClientVersion,
                        row.Observer.DeviceUptimeSeconds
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
                            row.Packet.Scope != null ? row.Packet.Scope.Name : null,
                            row.Packet.DisplayAlias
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
                .RetainedReceptions.Where(row => keys.Contains(row.Id))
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
        var receptions = db.RetainedReceptions.AsNoTracking();
        var query = ApplyFilter(db, policy, receptions, filter);
        if (filter.Search is { } search)
        {
            query = ApplySearch(db, query, search);
        }
        // Multi-statement search pages must agree on eligibility and visibility.
        await using var snapshot =
            filter.Search is not null
            && (aroundReceptionId.HasValue || (backward && boundary is not null))
                ? await db.Database.BeginTransactionAsync(
                    IsolationLevel.RepeatableRead,
                    cancellationToken
                )
                : null;
        if (aroundReceptionId is { } anchor)
        {
            boundary = await query
                .Where(row => row.Id == anchor)
                .Select(row => new Position(row.ArrivedAt, row.Id))
                .SingleOrDefaultAsync(cancellationToken);
        }
        var page = SeekReceptions(query, boundary, backward, aroundReceptionId.HasValue);
        var rows = await (
            filter.Search is null
                ? page.Take(limit).Select(Reception)
                : HydrateSearchPage(receptions, page, limit, backward)
        ).ToArrayAsync(cancellationToken);
        // first/after is also used by existing forward-only clients. Do not probe its opposite side.
        var opposite =
            rows.Length != 0
            && (backward || aroundReceptionId.HasValue)
            && boundary is { } position
            && await SeekReceptions(query, position, !backward, !aroundReceptionId.HasValue)
                .AnyAsync(cancellationToken);
        if (snapshot is not null)
        {
            await snapshot.CommitAsync(cancellationToken);
        }
        return new([.. rows], opposite);
    }

    internal static IQueryable<ReadReceptionResult> HydrateSearchPage(
        IQueryable<MeshPacketReception> receptions,
        IOrderedQueryable<MeshPacketReception> page,
        int limit,
        bool backward
    )
    {
        var keys = page.Take(limit).Select(row => row.Id);
        var selected = keys.Join(receptions, id => id, row => row.Id, (_, row) => row);
        return SeekReceptions(selected, null, backward, inclusive: false).Select(Reception);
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
                db,
                policy,
                db.RetainedReceptions.AsNoTracking().Where(row => row.Id == id),
                filter
            )
            .Select(Reception)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static readonly Expression<Func<StoredObserver, ObserverRow>> ObserverProjection =
        row =>
            new(
                row.Id,
                row.PublicKey,
                row.Name,
                row.ModifiedAt,
                row.LastOnlineAt,
                row.LastStatusAt,
                row.OnlineSince,
                row.StatusRegionCode,
                row.FirmwareVersion,
                row.HardwareModel,
                row.ClientVersion,
                row.DeviceUptimeSeconds
            );

    public async Task<ObserverRow?> ReadObserverAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db
            .Observers.AsNoTracking()
            .Where(row => row.Id == id)
            .Select(ObserverProjection)
            .SingleOrDefaultAsync(cancellationToken);
    }

    internal static IQueryable<MeshPacketReception> ApplyFilter(
        TrackingDbContext db,
        HopPrefixPolicy policy,
        IQueryable<MeshPacketReception> rows,
        ReceptionFilter filter
    ) =>
        ReceptionPredicates.Apply(
            filter.Forwarding is { } forwarding
                ? RepeaterTrafficManager.Forwarded(db, policy, rows, forwarding)
                : rows,
            filter.ObserverIds,
            filter.RegionCodes,
            filter.PacketTypes,
            filter.ArrivedFrom,
            filter.ArrivedTo
        );

    internal static IQueryable<MeshPacketReception> ApplySearch(
        TrackingDbContext db,
        IQueryable<MeshPacketReception> rows,
        PacketSearch search
    )
    {
        var term = search.Term;
        var prefixed = term.StartsWith("G-", StringComparison.OrdinalIgnoreCase);
        var code = prefixed ? term[2..] : term;
        var alias =
            code.Length <= PacketSearchValues.EncodedDigestLength
            && code.All(c =>
                char.IsAsciiLetterOrDigit(c)
                && PacketSearchValues.AliasAlphabet.Contains(char.ToUpperInvariant(c))
            )
                ? code.ToUpperInvariant()
                : null;
        var groupAlias = alias is { Length: >= PacketSearchValues.MinimumGroupAliasLength }
            ? "G-" + alias
            : null;
        if (prefixed)
        {
            alias = null;
        }

        var legacy =
            term.Length is >= 8 and <= 43
            && term.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? term
                : null;
        var hex =
            term.Length is 2 or 4 or 6 or 64 && term.All(char.IsAsciiHexDigit)
                ? term.ToLowerInvariant()
                : null;
        var key = hex is { Length: 64 } ? hex : null;
        var exactAlias = alias is { Length: >= PacketSearchValues.MinimumAliasLength }
            ? alias
            : null;
        var literal = HearingsOf(rows, LiteralPacketIds(db, term, alias, key is null ? hex : null));
        if (exactAlias is null && legacy is null && key is null && groupAlias is null)
        {
            return literal;
        }

        var exactIds = key is not null
            ? ExactHexPacketIds(db, key)
            : db
                .MeshPackets.Where(packet =>
                    (exactAlias != null && packet.DisplayAlias == exactAlias)
                    || (legacy != null && packet.ShortHash == legacy)
                    || (
                        !prefixed && groupAlias != null && packet.Content.DisplayAlias == groupAlias
                    )
                )
                .Select(packet => packet.Id);
        var exact = HearingsOf(rows, exactIds);
        if (prefixed && groupAlias != null)
        {
            // An explicit issued code takes priority, but an absent code must not
            // hide an existing legacy hash, verified name or visible message.
            var group = rows.Where(row => row.Packet!.Content.DisplayAlias == groupAlias);
            return group
                .Concat(exact.Where(_ => !group.Any()))
                .Concat(literal.Where(_ => !group.Any() && !exact.Any()));
        }
        // Check the whole filtered scope, not the current page or anchor.
        return exact.Concat(literal.Where(_ => !exact.Any()));
    }

    private static IQueryable<Guid> ExactHexPacketIds(TrackingDbContext db, string key)
    {
        var digest = Convert.FromHexString(key);
        var frames = db
            .MeshPackets.Where(packet => packet.PacketHash == digest)
            .Select(packet => packet.Id);
        return frames.Union(
            PacketIdsForContent(
                db,
                VerifiedAdverts(db).Where(content => content.VerifiedAdvertKey == key)
            )
        );
    }

    private static IQueryable<StoredPacketContent> VerifiedAdverts(TrackingDbContext db) =>
        db.PacketContents.Where(content =>
            content.Type == PacketType.Advert
            && content.SignatureVerification.Status == AdvertSignatureStatus.Verified
        );

    private static IQueryable<Guid> LiteralPacketIds(
        TrackingDbContext db,
        string term,
        string? alias,
        string? keyPrefix
    )
    {
        var foldedName = PacketSearchValues.FoldName(term);
        var adverts = PacketIdsForContent(
            db,
            VerifiedAdverts(db)
                .Where(content =>
                    (foldedName != "" && content.VerifiedAdvertName!.Contains(foldedName))
                    || (keyPrefix != null && content.VerifiedAdvertKey!.StartsWith(keyPrefix))
                )
        );
        var bodyPattern = ContainsPattern(term);
        var messages = db.ChatMessages.Where(message =>
            message.Channel.Public
            && message.Channel.Active
            && (
                (foldedName != "" && message.ClaimedSenderSearchName!.Contains(foldedName))
                || EF.Functions.ILike(
                    EF.Functions.Collate(
                        message.ClaimedSenderName != null
                        && message.Text.StartsWith(message.ClaimedSenderName + ": ")
                            ? message.Text.Substring(message.ClaimedSenderName.Length + 2)
                            : message.Text,
                        "pg_c_utf8"
                    ),
                    bodyPattern,
                    "\\"
                )
            )
        );
        var chatContents = messages.Join(
            db.PacketContents,
            message => (Guid?)message.Id,
            content => content.ChatMessageId,
            (_, content) => content
        );
        var chat = chatContents.Join(
            db.MeshPackets.Where(packet => packet.Type == PacketType.GroupText),
            content => content.Id,
            packet => packet.ContentId,
            (_, packet) => packet.Id
        );
        var matches = adverts.Union(chat);
        return alias is null
            ? matches
            : matches.Union(
                db.MeshPackets.Where(packet => packet.DisplayAlias!.StartsWith(alias))
                    .Select(packet => packet.Id)
            );
    }

    private static IQueryable<Guid> PacketIdsForContent(
        TrackingDbContext db,
        IQueryable<StoredPacketContent> contents
    ) =>
        contents.Join(
            db.MeshPackets,
            content => content.Id,
            packet => packet.ContentId,
            (_, packet) => packet.Id
        );

    private static IQueryable<MeshPacketReception> HearingsOf(
        IQueryable<MeshPacketReception> receptions,
        IQueryable<Guid> packetIds
    ) => packetIds.Join(receptions, id => (Guid?)id, row => row.PacketId, (_, row) => row);

    private static string ContainsPattern(string value) =>
        $"%{value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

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
                (row.OnlineSince != null && row.LastStatusAt != null && row.LastStatusAt > cutoff)
                == isOnline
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
                .Select(ObserverProjection)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<ObserverRow>> ReadObserversByPublicKeysAsync(
        IReadOnlyList<byte[]> publicKeys,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = publicKeys.ToArray();
        return
        [
            .. await db
                .Observers.AsNoTracking()
                .Where(row => keys.Contains(row.PublicKey))
                .Select(ObserverProjection)
                .ToArrayAsync(cancellationToken),
        ];
    }

    public async Task<ImmutableArray<ObserverPacketStats>> ReadObserverPacketStatsAsync(
        IReadOnlyList<Guid> ids,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var keys = ids.ToArray();
        var from = ReceptionPredicates.StoredBoundary(now - Duration.FromHours(1));
        var to = ReceptionPredicates.StoredBoundary(now);
        return
        [
            .. await db
                .EligibleReceptions.Where(row => keys.Contains(row.ObserverId))
                .GroupBy(row => row.ObserverId)
                .Select(group => new ObserverPacketStats(
                    group.Key,
                    group.LongCount(row => row.ArrivedAt >= from && row.ArrivedAt < to),
                    group.LongCount(),
                    group.Max(row => row.ArrivedAt),
                    group
                        .OrderByDescending(row => row.ArrivedAt)
                        .ThenByDescending(row => row.Id)
                        .Select(row => row.RegionCode)
                        .First()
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
        var query = ApplyFilter(
            db,
            policy,
            db.EligibleReceptions,
            filter with
            {
                ArrivedFrom = from,
                ArrivedTo = to,
            }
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
            .ReceptionPathAssessments.Where(row =>
                keys.Contains(row.ReceptionId)
                && db.RetainedReceptions.Any(r => r.Id == row.ReceptionId)
            )
            .Select(row => new
            {
                row.ReceptionId,
                row.AssessedAt,
                row.PolicyVersion,
                row.Reception.Packet!.PathPrefixWidth,
                row.Reception.Packet.PathPrefixes,
                Result = AssessmentSnapshotText.FromJsonb(row.Result),
            })
            .Select(row => new StoredAssessment(
                row.ReceptionId,
                row.AssessedAt,
                row.PolicyVersion,
                row.PathPrefixWidth,
                row.PathPrefixes,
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
            var assessment = PathAssessmentSnapshot.Read(json, stored.Width, stored.Prefixes);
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
        int Width,
        string[]? Prefixes,
        string? Result
    );
}
