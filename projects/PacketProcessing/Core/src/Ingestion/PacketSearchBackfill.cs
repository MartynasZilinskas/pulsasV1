using System.Data;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public static class PacketSearchBackfill
{
    public static async Task<(Guid? Next, int Unfilled)> FillAliasesAsync(
        TrackingDbContext database,
        Guid? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        ValidateLimit(limit);
        var pending = database.MeshPackets.Where(row => row.DisplayAlias == null);
        if (after is { } position)
        {
            pending = pending.Where(row => row.Id.CompareTo(position) > 0);
        }

        var ids = await pending
            .OrderBy(row => row.Id)
            .Select(row => row.Id)
            .Take(limit)
            .ToArrayAsync(cancellationToken);
        var unfilled = 0;
        foreach (var id in ids)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            if (!await PacketAliasDelivery.TryIssueAsync(database, id, cancellationToken))
            {
                unfilled++;
            }
            await transaction.CommitAsync(cancellationToken);
        }

        return (ids.Length == 0 ? null : ids[^1], unfilled);
    }

    public static async Task<(Guid? Next, int Unfilled)> FillAdvertsAsync(
        TrackingDbContext database,
        Guid? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        ValidateLimit(limit);
        // Previously projected adverts may still have the old, accent-sensitive name value.
        var pending = database.PacketContents.Where(row =>
            row.Type == PacketType.Advert
            && row.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
            && row.SignatureVerification.Status == AdvertSignatureStatus.Verified
            && row.PayloadFacts != null
        );
        var page = after is { } position
            ? pending.Where(row => row.Id.CompareTo(position) > 0)
            : pending;
        var rows = await page.OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.PayloadFacts,
                row.VerifiedAdvertKey,
                row.VerifiedAdvertName,
            })
            .Take(limit)
            .ToArrayAsync(cancellationToken);
        var unfilled = 0;
        foreach (var row in rows)
        {
            var (key, name) = AdvertSearchFacts.Read(
                PacketType.Advert,
                MeshCorePacket.SupportedPayloadVersion,
                AdvertSignatureStatus.Verified,
                row.PayloadFacts
            );
            if (key is null)
            {
                unfilled++;
                continue;
            }

            if (key == row.VerifiedAdvertKey && name == row.VerifiedAdvertName)
            {
                continue;
            }

            await pending
                .Where(content =>
                    content.Id == row.Id
                    && content.VerifiedAdvertKey == row.VerifiedAdvertKey
                    && content.VerifiedAdvertName == row.VerifiedAdvertName
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(content => content.VerifiedAdvertKey, key)
                            .SetProperty(content => content.VerifiedAdvertName, name),
                    cancellationToken
                );
        }

        return (rows.Length == 0 ? null : rows[^1].Id, unfilled);
    }

    public static async Task<(Guid? Next, int Unfilled)> FillSenderClaimsAsync(
        TrackingDbContext database,
        Guid? after,
        int limit,
        CancellationToken cancellationToken
    )
    {
        ValidateLimit(limit);
        var pending = database.ChatMessages.Where(message =>
            message.ClaimedSenderSearchName == null
            && message.Channel.Public
            && message.Channel.Active
            && database.PacketContents.Any(content =>
                content.ChatMessageId == message.Id
                && content.Type == PacketType.GroupText
                && content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
            )
        );
        var page = after is { } position
            ? pending.Where(message => message.Id.CompareTo(position) > 0)
            : pending;
        var rows = await page.OrderBy(message => message.Id)
            .Select(message => new
            {
                message.Id,
                message.Text,
                message.ClaimedSenderName,
            })
            .Take(limit)
            .ToArrayAsync(cancellationToken);
        var unfilled = 0;
        foreach (var row in rows)
        {
            if ((row.ClaimedSenderName ?? GroupTextSenderClaim.Read(row.Text)) is not { } claim)
            {
                unfilled++;
                continue;
            }

            var searchName = PacketSearchValues.FoldName(claim);
            await pending
                .Where(message =>
                    message.Id == row.Id
                    && message.Text == row.Text
                    && message.ClaimedSenderName == row.ClaimedSenderName
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(message => message.ClaimedSenderName, claim)
                            .SetProperty(message => message.ClaimedSenderSearchName, searchName),
                    cancellationToken
                );
        }

        return (rows.Length == 0 ? null : rows[^1].Id, unfilled);
    }

    private static void ValidateLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 500);
    }
}
