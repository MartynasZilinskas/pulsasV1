using Funcky.Monads;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.Persistence.Packets;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.PacketProcessing.Core.Interpretation;

public class PacketPayloadManager(IClock clock) : IPacketPayloadManager
{
    public void Interpret(StoredPacketContent content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (content.PayloadFacts is not null)
        {
            return;
        }

        content.PayloadFacts =
            content.PayloadVersion != MeshCorePacket.SupportedPayloadVersion ? new()
            : content.Type == PacketType.Advert ? InterpretAdvert(content)
            : PacketPayloadDecoder.Decode(content.Type, content.Payload);
    }

    private PacketPayloadFactsDto InterpretAdvert(StoredPacketContent content) =>
        AdvertInterpreter
            .Interpret(content.Payload)
            .Match(
                left: error =>
                {
                    content.SignatureVerification = new()
                    {
                        Status = AdvertSignatureStatus.Malformed,
                    };
                    content.AdvertRejection = $"MalformedAdvert:{error}";
                    return new PacketPayloadFactsDto(
                        PublicKey: content.Payload.Length >= 32
                            ? Convert.ToHexStringLower(content.Payload.AsSpan(0, 32))
                            : null
                    );
                },
                right: advert => RecordAdvert(content, advert)
            );

    private PacketPayloadFactsDto RecordAdvert(
        StoredPacketContent content,
        PayloadInterpretation.Advert advert
    )
    {
        var checkedAt = clock.GetCurrentInstant();
        content.SignatureVerification = advert.SignatureValidation.Match(
            left: error => new AdvertSignatureVerification
            {
                Status = AdvertSignatureStatus.InvalidSignature,
                FailureReason = error.Kind,
                CheckedAt = checkedAt,
            },
            right: _ => new AdvertSignatureVerification
            {
                Status = AdvertSignatureStatus.Verified,
                CheckedAt = checkedAt,
            }
        );
        if (content.SignatureVerification.Status == AdvertSignatureStatus.InvalidSignature)
        {
            content.AdvertRejection = "InvalidSignature";
        }

        var claims = advert.AppData.RightOrNone().Flatten().ToNullable();
        var facts = new PacketPayloadFactsDto(
            PublicKey: Convert.ToHexStringLower(advert.Payload.PublicKey.AsSpan()),
            Advert: new(
                advert.Payload.Timestamp,
                claims?.Name,
                claims?.RoleCode,
                claims?.LatitudeMicrodegrees,
                claims?.LongitudeMicrodegrees,
                claims?.Sensor
            )
        );
        var (key, name) = AdvertSearchFacts.Read(
            content.Type,
            content.PayloadVersion,
            content.SignatureVerification.Status,
            facts
        );
        content.VerifiedAdvertKey = key;
        content.VerifiedAdvertName = name;
        return facts;
    }
}
