using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.Core.Processing;
using Pulsas.Persistence;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public static class BlockedReports
{
    public static async Task<bool> IsBlockedAsync(
        TrackingDbContext db,
        IPacketProcessingManager.Input input,
        bool status,
        CancellationToken cancellationToken
    )
    {
        var key = Convert.FromHexString(input.Context.ExpectedObserver);
        if (
            await db.IdentityPolicies.AnyAsync(
                p => p.Blocked && p.PublicKey == key,
                cancellationToken
            )
        )
        {
            return true;
        }
        if (status || !await db.IdentityPolicies.AnyAsync(p => p.Blocked, cancellationToken))
        {
            return false;
        }
        return await PacketProcessingManager
            .ProcessReport(input)
            .Match(
                left: _ => Task.FromResult(false),
                right: report =>
                    report.Packet is PacketOutcome.Decoded decoded
                        ? SignedAsync(
                            db,
                            decoded.Packet.PacketType,
                            decoded.Packet.PayloadVersion,
                            decoded.Packet.Payload.ToArray(),
                            cancellationToken
                        )
                        : Task.FromResult(false)
            );
    }

    public static async Task<bool> SignedAsync(
        TrackingDbContext db,
        PacketType type,
        int version,
        byte[] payload,
        CancellationToken cancellationToken
    )
    {
        if (
            type != PacketType.Advert
            || version != MeshCorePacket.SupportedPayloadVersion
            || !AdvertCodec.TryDecode(payload, out var advert)
        )
        {
            return false;
        }
        var key = advert.PublicKey.ToArray();
        return await db.IdentityPolicies.AnyAsync(
                p => p.Blocked && p.PublicKey == key,
                cancellationToken
            ) && AdvertCodec.ValidateSignature(advert).Match(left: _ => false, right: _ => true);
    }
}
