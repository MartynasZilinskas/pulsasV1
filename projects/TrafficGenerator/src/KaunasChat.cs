using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;

namespace Pulsas.TrafficGenerator;

internal class KaunasChat(string channel, string scope) : IDisposable
{
    private readonly GroupChannelKey channelKey = GroupChannelKey.FromHashtag(channel);
    private readonly byte[] scopeKey = SHA256.HashData(Encoding.UTF8.GetBytes(scope))[..16];

    internal (string First, string Second) EncodeHearings(
        GroupTextMessage message,
        ReadOnlySpan<byte> firstPath,
        ReadOnlySpan<byte> secondPath,
        int pathWidth
    )
    {
        var payload = GroupTextCodec
            .Encode(message, channelKey)
            .Match(
                left: error =>
                    throw new InvalidOperationException(
                        $"Invalid synthetic GroupText: {error.Kind}."
                    ),
                right: bytes => bytes
            );

        // MeshCore TransportKey::calcTransportCode authenticates payload type and encoded payload, not the path.
        byte[] authenticated = [(byte)PacketType.GroupText, .. payload];
        var mac = HMACSHA256.HashData(scopeKey, authenticated);
        byte[] codes = [mac[0], mac[1], 0, 0];
        if (codes[0] == 0 && codes[1] == 0)
        {
            codes[0] = 1;
        }
        else if (codes[0] == 255 && codes[1] == 255)
        {
            codes[0] = 254;
        }
        return (Encode(firstPath), Encode(secondPath));

        string Encode(ReadOnlySpan<byte> path) =>
            Convert.ToHexStringLower(
                PacketCodec.Encode(
                    PacketCodec.Create(
                        RouteType.TransportFlood,
                        PacketType.GroupText,
                        payload,
                        path,
                        pathWidth,
                        codes
                    )
                )
            );
    }

    public void Dispose()
    {
        channelKey.Dispose();
        GC.SuppressFinalize(this);
    }
}
