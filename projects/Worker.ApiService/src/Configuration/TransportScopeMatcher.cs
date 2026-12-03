using System.Security.Cryptography;
using Funcky.Monads;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Ingestion;

namespace Pulsas.Worker.ApiService.Configuration;

public class TransportScopeMatcher(PacketConfiguration configuration) : ITransportScopeMatcher
{
    public Option<string> MatchPublicScope(MeshCorePacket packet)
    {
        if (
            !packet.HasTransportCodes
            || !packet.IsSupportedVersion
            || (packet.TransportCodes[0] == 0 && packet.TransportCodes[1] == 0)
        )
        {
            return Option<string>.None;
        }

        Span<byte> data = stackalloc byte[packet.Payload.Length + 1];
        data[0] = (byte)packet.PacketType;
        packet.Payload.AsSpan().CopyTo(data[1..]);
        Span<byte> mac = stackalloc byte[32];
        ConfiguredTransportScope? match = null;
        foreach (var scope in configuration.Scopes)
        {
            HMACSHA256.HashData(scope.Key.AsSpan(), data, mac);
            var first = (mac[0], mac[1]) switch
            {
                (0, 0) => 1,
                (255, 255) => 254,
                _ => mac[0],
            };
            if (first != packet.TransportCodes[0] || mac[1] != packet.TransportCodes[1])
            {
                continue;
            }
            if (match is not null)
            {
                return Option<string>.None;
            }
            match = scope;
        }
        return match is not null && match.Name.StartsWith('#')
            ? Option.Some(match.Name)
            : Option<string>.None;
    }
}
