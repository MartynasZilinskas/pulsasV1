using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.TrafficGenerator.Simulation;

namespace Pulsas.TrafficGenerator;

internal class KaunasChat(string channel, string scope) : IDisposable
{
    private readonly GroupChannelKey channelKey = GroupChannelKey.FromHashtag(channel);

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

        var codes = ConversationPackets.ScopeTransportCodes(scope, payload);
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
