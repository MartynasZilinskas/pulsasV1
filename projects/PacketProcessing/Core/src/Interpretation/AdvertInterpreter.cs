using Funcky.Monads;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Processing;

namespace Pulsas.PacketProcessing.Core.Interpretation;

internal static class AdvertInterpreter
{
    internal static Either<AdvertDecodeError, PayloadInterpretation.Advert> Interpret(
        ReadOnlySpan<byte> payload
    ) =>
        AdvertCodec
            .Decode(payload)
            .Select(advert => new PayloadInterpretation.Advert(
                advert,
                AdvertCodec.ValidateSignature(advert),
                AdvertAppDataCodec.Decode(advert.AppData.AsSpan())
            ));
}
