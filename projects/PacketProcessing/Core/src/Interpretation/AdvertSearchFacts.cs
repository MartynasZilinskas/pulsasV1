using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Processing;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.PacketProcessing.Core.Interpretation;

internal static class AdvertSearchFacts
{
    internal static (string? Key, string? Name) Read(
        PacketType type,
        short version,
        AdvertSignatureStatus signature,
        PacketPayloadFactsDto? facts
    )
    {
        if (
            type != PacketType.Advert
            || version != MeshCorePacket.SupportedPayloadVersion
            || signature != AdvertSignatureStatus.Verified
            || facts is not { PublicKey: { Length: 64 } key, Advert: { } advert }
            || !key.All(char.IsAsciiHexDigit)
        )
        {
            return (null, null);
        }

        return (
            key.ToLowerInvariant(),
            advert.Name is { Length: > 0 } name && !name.Contains('\0')
                ? PacketSearchValues.FoldName(name)
                : null
        );
    }
}
