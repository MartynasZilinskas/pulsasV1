using Funcky;
using Funcky.Monads;
using Pulsas.MeshCore.Payloads.Adverts;

namespace Pulsas.PacketProcessing.Contracts.Processing;

public static class PayloadInterpretation
{
    public record Advert(
        AdvertPayload Payload,
        Either<AdvertSignatureError, Unit> SignatureValidation,
        Either<AdvertAppDataDecodeError, Option<AdvertAppData>> AppData
    )
    {
        public AdvertSignatureStatus Signature =>
            SignatureValidation.Match(
                left: _ => AdvertSignatureStatus.Invalid,
                right: _ => AdvertSignatureStatus.Verified
            );
    }
}
