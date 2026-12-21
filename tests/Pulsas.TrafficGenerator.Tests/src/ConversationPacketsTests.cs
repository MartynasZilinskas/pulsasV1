using System.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class ConversationPacketsTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    [Theory]
    [InlineData(RouteType.Direct, 1)]
    [InlineData(RouteType.Direct, 3)]
    [InlineData(RouteType.Flood, 2)]
    public void Advert_roundtrips_with_a_valid_signature(RouteType route, int width)
    {
        using var key = AdvertSigningKey.Generate();
        var claims = new AdvertAppData(
            NodeRole.Repeater,
            54_911_080,
            23_892_600,
            Name: "LT-KM ROOT ED"
        );
        var packet = ConversationPackets.Advert(key, claims, At, width, route);

        Assert.Equal(route, packet.RouteType);
        Assert.Equal(PacketType.Advert, packet.PacketType);
        Assert.Equal(0, packet.PathCount);
        Assert.Empty(packet.Path);
        Assert.Empty(packet.TransportCodes);
        Assert.Equal(width, packet.PathWidth);
        Assert.Equal(packet.Payload.ToArray(), Roundtrip(packet).Payload.ToArray());

        var advert = AdvertCodec
            .Decode(packet.Payload.AsSpan())
            .Match(
                left: error => throw new InvalidOperationException($"Decode failed: {error}."),
                right: value => value
            );
        Assert.Equal(key.PublicKey.ToArray(), advert.PublicKey.ToArray());
        Assert.Equal(At.ToUnixTimeSeconds(), advert.Timestamp);
        Assert.True(
            AdvertCodec.ValidateSignature(advert).Match(left: _ => false, right: _ => true)
        );
        var appData = AdvertAppDataCodec
            .Decode(advert.AppData.AsSpan())
            .Match(
                left: error => throw new InvalidOperationException($"Decode failed: {error}."),
                right: value => value.Match<AdvertAppData?>(none: () => null, some: data => data)
            );
        Assert.Equal(claims, appData);
    }

    [Theory]
    [InlineData(RouteType.TransportFlood)]
    [InlineData(RouteType.TransportDirect)]
    public void Advert_rejects_transport_routes_without_scope_codes(RouteType route)
    {
        using var key = AdvertSigningKey.Generate();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConversationPackets.Advert(key, new(NodeRole.Repeater), At, 2, route)
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Advert_rejects_an_invalid_path_width(int width)
    {
        using var key = AdvertSigningKey.Generate();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConversationPackets.Advert(key, new(NodeRole.Repeater), At, width, RouteType.Flood)
        );
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4_294_967_296)]
    public void Advert_rejects_timestamps_outside_the_wire_range(long seconds)
    {
        using var key = AdvertSigningKey.Generate();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConversationPackets.Advert(
                key,
                new(NodeRole.Repeater),
                DateTimeOffset.FromUnixTimeSeconds(seconds),
                2,
                RouteType.Flood
            )
        );
    }

    [Fact]
    public void Advert_rejects_claims_that_cannot_be_advertised()
    {
        using var key = AdvertSigningKey.Generate();
        var claims = new AdvertAppData(NodeRole.Repeater, Name: new string('x', 32));
        Assert.Throws<InvalidOperationException>(() =>
            ConversationPackets.Advert(key, claims, At, 2, RouteType.Flood)
        );
    }

    [Fact]
    public void A_tampered_advert_payload_no_longer_validates()
    {
        using var key = AdvertSigningKey.Generate();
        var packet = ConversationPackets.Advert(
            key,
            new AdvertAppData(NodeRole.Client, Name: "conversation"),
            At,
            2,
            RouteType.Flood
        );
        var tampered = packet.Payload.SetItem(36, (byte)(packet.Payload[36] ^ 1));
        var advert = AdvertCodec
            .Decode(tampered.AsSpan())
            .Match(
                left: error => throw new InvalidOperationException($"Decode failed: {error}."),
                right: value => value
            );
        Assert.False(
            AdvertCodec.ValidateSignature(advert).Match(left: _ => false, right: _ => true)
        );
    }

    [Fact]
    public void Unscoped_chat_is_an_ordinary_flood_group_text()
    {
        using var key = GroupChannelKey.FromHashtag("#test");
        const string text = "Labas, Kaunas! 🦗";
        var packet = ConversationPackets.Chat("#test", null, "Rūta", text, At, 2);

        Assert.Equal(RouteType.Flood, packet.RouteType);
        Assert.Equal(PacketType.GroupText, packet.PacketType);
        Assert.Equal(0, packet.PathCount);
        Assert.Empty(packet.TransportCodes);
        Assert.Equal(2, packet.PathWidth);
        var decoded = Roundtrip(packet);
        Assert.Equal(packet.Payload.ToArray(), decoded.Payload.ToArray());

        var message = Decode(packet, key);
        Assert.Equal($"Rūta: {text}", message.Text);
        Assert.Equal(At.ToUnixTimeSeconds(), message.Timestamp);
        Assert.Equal(0, message.Attempt);
    }

    [Fact]
    public void Scoped_chat_is_a_transport_flood_bound_to_the_scope()
    {
        using var key = GroupChannelKey.FromHashtag("#test");
        var packet = ConversationPackets.Chat("#test", "#lt", "Ąžuolas", "Sveiki!", At, 3);

        Assert.Equal(RouteType.TransportFlood, packet.RouteType);
        Assert.Equal(PacketType.GroupText, packet.PacketType);
        Assert.Equal(0, packet.PathCount);
        Assert.Equal(3, packet.PathWidth);
        Assert.Equal(4, packet.TransportCodes.Length);
        Assert.Equal(0, packet.TransportCodes[2]);
        Assert.Equal(0, packet.TransportCodes[3]);
        Assert.NotEqual((0, 0), (packet.TransportCodes[0], packet.TransportCodes[1]));
        Assert.NotEqual((255, 255), (packet.TransportCodes[0], packet.TransportCodes[1]));
        Assert.Equal(packet.TransportCodes.ToArray(), Roundtrip(packet).TransportCodes.ToArray());

        Assert.Equal("Ąžuolas: Sveiki!", Decode(packet, key).Text);
        Assert.Equal(
            Convert.ToHexString(packet.TransportCodes.AsSpan()),
            Convert.ToHexString(
                ConversationPackets
                    .Chat("#test", "#lt", "Ąžuolas", "Sveiki!", At, 3)
                    .TransportCodes.AsSpan()
            )
        );
        Assert.NotEqual(
            Convert.ToHexString(packet.TransportCodes.AsSpan()),
            Convert.ToHexString(
                ConversationPackets
                    .Chat("#test", "#pl", "Ąžuolas", "Sveiki!", At, 3)
                    .TransportCodes.AsSpan()
            )
        );
        Assert.NotEqual(
            Convert.ToHexString(packet.TransportCodes.AsSpan()),
            Convert.ToHexString(
                ConversationPackets
                    .Chat("#test", "#lt", "Ąžuolas", "Iki!", At, 3)
                    .TransportCodes.AsSpan()
            )
        );
    }

    [Fact]
    public void Another_channel_key_cannot_read_a_chat_packet()
    {
        using var key = GroupChannelKey.FromHashtag("#test");
        var packet = ConversationPackets.Chat("#pulsas-lab", "#lab", "sensor", "Lab only.", At, 1);
        Assert.Equal(GroupTextDecodeErrorKind.ChannelMismatch, DecodeError(packet, key));
    }

    [Fact]
    public void A_tampered_chat_payload_fails_group_text_authentication()
    {
        using var key = GroupChannelKey.FromHashtag("#test");
        var packet = ConversationPackets.Chat("#test", "#lt", "Rūta", "Sveiki!", At, 1);
        var payload = packet.Payload.ToArray();
        payload[^1] ^= 1;
        Assert.Equal(
            GroupTextDecodeErrorKind.MacMismatch,
            GroupTextCodec
                .Decode(payload, key)
                .Match(
                    left: error => error.Kind,
                    right: _ => throw new InvalidOperationException("Expected MAC failure.")
                )
        );
    }

    [Theory]
    [InlineData("test")]
    [InlineData("#")]
    [InlineData("")]
    public void Chat_rejects_an_invalid_channel(string channel)
    {
        Assert.Throws<ArgumentException>(() =>
            ConversationPackets.Chat(channel, null, "Rūta", "Sveiki!", At, 1)
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Chat_rejects_a_blank_scope(string scope)
    {
        Assert.Throws<ArgumentException>(() =>
            ConversationPackets.Chat("#test", scope, "Rūta", "Sveiki!", At, 1)
        );
    }

    [Fact]
    public void Chat_rejects_a_blank_sender()
    {
        Assert.Throws<ArgumentException>(() =>
            ConversationPackets.Chat("#test", null, " ", "Sveiki!", At, 1)
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Chat_rejects_an_invalid_path_width(int width)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConversationPackets.Chat("#test", null, "Rūta", "Sveiki!", At, width)
        );
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4_294_967_296)]
    public void Chat_rejects_timestamps_outside_the_wire_range(long seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ConversationPackets.Chat(
                "#test",
                null,
                "Rūta",
                "Sveiki!",
                DateTimeOffset.FromUnixTimeSeconds(seconds),
                1
            )
        );
    }

    [Fact]
    public void Chat_rejects_text_that_group_text_cannot_encode()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ConversationPackets.Chat("#test", null, "R", "\0", At, 1)
        );
        Assert.Throws<InvalidOperationException>(() =>
            ConversationPackets.Chat("#test", null, "R", new string('x', 172), At, 1)
        );
    }

    [Fact]
    public void Message_examples_are_deterministic_and_fit_group_text()
    {
        Assert.Equal(ConversationPackets.Message(0), ConversationPackets.Message(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ConversationPackets.Message(-1));

        for (var index = 0; index < 20; index++)
        {
            var message = ConversationPackets.Message(index);
            Assert.StartsWith("#", message.Channel, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(message.Text));
            Assert.InRange(Encoding.UTF8.GetByteCount(message.Text), 1, 171);
            // The sender prefix is part of the GroupText payload, not part of the example.
            Assert.InRange(Encoding.UTF8.GetByteCount($"Rūta: {message.Text}"), 1, 171);
        }
    }

    [Fact]
    public void Message_examples_cover_the_required_conversation_shapes()
    {
        var messages = Enumerable.Range(0, 16).Select(ConversationPackets.Message).ToArray();

        Assert.Contains(messages, message => message.Channel == "#test");
        Assert.Contains(messages, message => message.Channel != "#test");
        Assert.Contains(messages, message => message.Channel == "#test" && message.Scope is null);
        Assert.Contains(messages, message =>
            message.Channel == "#test" && message.Scope is not null
        );
        Assert.Contains(messages, message =>
            message.Text.Any(character => "ąčęėįšųūžĄČĘĖĮŠŲŪŽ".Contains(character))
        );
        Assert.Contains(messages, message => message.Text.Contains("🦗", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.Text.Contains("https://", StringComparison.Ordinal)
        );
        Assert.Contains(messages, message =>
            message.Text.Contains("quiet", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Contains(messages, message =>
            message.Text.Contains("busy", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Contains(messages, message => Encoding.UTF8.GetByteCount(message.Text) > 100);
        Assert.Contains(messages.GroupBy(message => message), group => group.Count() > 1);
    }

    [Fact]
    public void Message_examples_roundtrip_on_their_own_channel_but_not_the_default_channel()
    {
        using var defaultKey = GroupChannelKey.FromHashtag("#test");
        for (var index = 0; index < 16; index++)
        {
            var message = ConversationPackets.Message(index);
            using var channelKey = GroupChannelKey.FromHashtag(message.Channel);
            var packet = ConversationPackets.Chat(
                message.Channel,
                message.Scope,
                "Rūta",
                message.Text,
                At,
                2
            );
            Assert.Equal($"Rūta: {message.Text}", Decode(packet, channelKey).Text);
            if (message.Channel != "#test")
            {
                Assert.Equal(
                    GroupTextDecodeErrorKind.ChannelMismatch,
                    DecodeError(packet, defaultKey)
                );
            }
        }
    }

    private static MeshCorePacket Roundtrip(MeshCorePacket packet)
    {
        var bytes = PacketCodec.Encode(packet);
        Assert.True(PacketCodec.TryDecode(bytes, out var decoded));
        Assert.Equal(bytes, PacketCodec.Encode(decoded!));
        return decoded!;
    }

    private static GroupTextMessage Decode(MeshCorePacket packet, GroupChannelKey key) =>
        GroupTextCodec
            .Decode(packet.Payload.AsSpan(), key)
            .Match(
                left: error => throw new InvalidOperationException($"Decode failed: {error}."),
                right: message => message
            );

    private static GroupTextDecodeErrorKind DecodeError(
        MeshCorePacket packet,
        GroupChannelKey key
    ) =>
        GroupTextCodec
            .Decode(packet.Payload.AsSpan(), key)
            .Match(
                left: error => error.Kind,
                right: _ => throw new InvalidOperationException("Expected decode failure.")
            );
}
