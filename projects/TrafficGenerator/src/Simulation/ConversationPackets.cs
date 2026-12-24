using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;

namespace Pulsas.TrafficGenerator.Simulation;

// Synthetic conversation and advert wire packets. Payload semantics stay with MeshCore codecs.
public static class ConversationPackets
{
    private static readonly ImmutableArray<(string Channel, string? Scope, string Text)> Messages =
    [
        ("#test", "#lt", "Labas rytas! Quiet check-in from the river path."),
        ("#test", null, "Listening for replies on the public channel."),
        ("#test", "#lt", "Busy evening: three groups just called in at once."),
        ("#test", "#lt", "Signal report 5 by 9 near the old town. 🦗"),
        ("#test", null, "Map: https://map.example.invalid/kaunas shows the meeting point."),
        ("#test", "#lt", "Ąžuolas, Rūta, Živilė ir Šarūnas susitinka prie upės."),
        ("#pulsas-lab", "#lab", "Synthetic lab check-in. Is the relay online?"),
        ("#pulsas-lab", null, "Unscoped side channel for the generator."),
        ("#test", "#lt", "Ping. Awaiting a reply."),
        ("#test", "#lt", "Ping. Awaiting a reply."),
        (
            "#test",
            null,
            "Long check-in: the river path is clear, the bridge repeater is up, "
                + "and the group is still chatting on the channel."
        ),
    ];

    public static MeshCorePacket Advert(
        AdvertSigningKey key,
        AdvertAppData claims,
        DateTimeOffset at,
        int width,
        RouteType route
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(claims);
        ValidateWidth(width);
        if (route is not (RouteType.Flood or RouteType.Direct))
        {
            throw new ArgumentOutOfRangeException(
                nameof(route),
                route,
                "ADVERT packets support flood and direct routes."
            );
        }

        ValidateTimestamp(at);
        var payload = ObserverReports.SignAdvert(key, claims, at);
        return PacketCodec.Create(route, PacketType.Advert, payload, pathWidth: width);
    }

    public static MeshCorePacket Chat(
        string channel,
        string? scope,
        string sender,
        string text,
        DateTimeOffset at,
        int width
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(sender);
        ArgumentNullException.ThrowIfNull(text);
        ValidateWidth(width);
        ValidateTimestamp(at);

        using var key =
            channel == "Public"
                ? GroupChannelKey.StandardPublic()
                : GroupChannelKey.FromHashtag(channel);
        var message = new GroupTextMessage(
            checked((uint)at.ToUnixTimeSeconds()),
            $"{sender}: {text}"
        );
        var payload = GroupTextCodec
            .Encode(message, key)
            .Match(
                left: error =>
                    throw new InvalidOperationException(
                        $"Invalid synthetic GroupText: {error.Kind}."
                    ),
                right: bytes => bytes
            );

        return scope is null
            ? PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, pathWidth: width)
            : PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.GroupText,
                payload,
                pathWidth: width,
                transportCodes: ScopeTransportCodes(scope, payload)
            );
    }

    public static (string Channel, string? Scope, string Text) Message(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        return Messages[index % Messages.Length];
    }

    internal static byte[] ScopeTransportCodes(
        string scope,
        ReadOnlySpan<byte> payload,
        PacketType type = PacketType.GroupText
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var scopeKey = SHA256.HashData(Encoding.UTF8.GetBytes(scope))[..16];
        try
        {
            // MeshCore TransportKey::calcTransportCode authenticates payload type and encoded payload, not the path.
            byte[] authenticated = [(byte)type, .. payload];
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

            return codes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scopeKey);
        }
    }

    private static void ValidateWidth(int width)
    {
        if (width is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                "Path width must be 1, 2 or 3."
            );
        }
    }

    private static void ValidateTimestamp(DateTimeOffset at)
    {
        if (at.ToUnixTimeSeconds() is < 0 or > uint.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                at,
                "Timestamp must fit an unsigned Unix-second value."
            );
        }
    }
}
