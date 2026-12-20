using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Packets;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public static class PacketAliasDelivery
{
    private const string Savepoint = "packet_alias";

    // The unique index arbitrates concurrent inserts. Delivery retries the capture
    // against the committed winner, without ever updating an issued group code.
    internal static async Task<string> NewGroupAliasAsync(
        TrackingDbContext database,
        byte type,
        byte version,
        byte[] payloadHash,
        CancellationToken cancellationToken
    )
    {
        byte[] identity = [type, version, .. payloadHash];
        var digest = SHA256.HashData(identity);
        var encoded = Encode(digest);
        for (
            var length = PacketSearchValues.MinimumGroupAliasLength;
            length <= encoded.Length;
            length++
        )
        {
            var candidate = "G-" + encoded[..length];
            if (
                !await database.PacketContents.AnyAsync(
                    row => row.DisplayAlias == candidate,
                    cancellationToken
                )
            )
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("No unique group alias available.");
    }

    public static async Task<bool> TryIssueAsync(
        TrackingDbContext database,
        Guid packetId,
        CancellationToken cancellationToken
    )
    {
        var transaction = database.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Packet alias issuance requires a delivery transaction."
            );
        var target = database.MeshPackets.Where(packet => packet.Id == packetId);
        var packet = await target
            .AsNoTracking()
            .Select(row => new { row.DisplayAlias, row.PacketHash })
            .SingleOrDefaultAsync(cancellationToken);
        if (packet is null || packet.DisplayAlias is not null)
        {
            return true;
        }

        var encoding = Encode(packet.PacketHash);
        var length = PacketSearchValues.MinimumAliasLength;
        var attempts = PacketSearchValues.EncodedDigestLength - length + 2;
        while (length <= encoding.Length && attempts-- > 0)
        {
            var candidate = encoding[..length];
            var owner = await ReadOwnerAsync(database, candidate, cancellationToken);
            if (owner is not null && owner.AsSpan().SequenceEqual(packet.PacketHash))
            {
                return true;
            }
            if (owner is not null)
            {
                length++;
            }
            else if (await TryUpdateAsync(target, candidate, transaction, cancellationToken))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<byte[]?> ReadOwnerAsync(
        TrackingDbContext database,
        string candidate,
        CancellationToken cancellationToken
    ) =>
        await database
            .MeshPackets.AsNoTracking()
            .Where(row => row.DisplayAlias == candidate)
            .Select(row => row.PacketHash)
            .SingleOrDefaultAsync(cancellationToken);

    private static async Task<bool> TryUpdateAsync(
        IQueryable<MeshPacket> target,
        string candidate,
        IDbContextTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            // ExecuteUpdate leaves no failed tracked entity; a zero-row update never renames a winner.
            await target
                .Where(row => row.DisplayAlias == null)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.DisplayAlias, candidate),
                    cancellationToken
                );
        }
        catch (PostgresException exception)
            when (PostgresWriteErrors.PublicUniqueViolation(exception)
                    is ("packets", "ux_packets_display_alias")
            )
        {
            await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken);
            await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
            return false;
        }

        await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
        return true;
    }

    internal static string Encode(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != 32)
        {
            throw new ArgumentException("Expected a SHA-256 digest.", nameof(digest));
        }

        Span<char> encoded = stackalloc char[PacketSearchValues.EncodedDigestLength];
        // Most-significant bit first, keeping leading zeros and right-padding the final group.
        for (var index = 0; index < encoded.Length; index++)
        {
            var offset = index * 5;
            var byteIndex = offset / 8;
            var bits =
                (digest[byteIndex] << 8)
                | (byteIndex + 1 < digest.Length ? digest[byteIndex + 1] : 0);
            encoded[index] = PacketSearchValues.AliasAlphabet[(bits >> (11 - offset % 8)) & 31];
        }
        return new(encoded);
    }
}
