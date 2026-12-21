using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class PeerExchangesTests
{
    [Fact]
    public void A_listener_without_MQTT_can_still_acknowledge_radio_delivery()
    {
        using var network = Network();
        network.SetState("listener", reporting: false);
        var reports = Run(network, 7);
        Assert.DoesNotContain(reports, r => r.ObserverId == "listener");
        Assert.NotEmpty(Heard(reports, "sender", PacketType.Ack));
        network.SetState("listener", radio: false);
        Assert.Empty(Heard(Run(network, 7), "sender", PacketType.Ack));
    }

    [Fact]
    public void Cases_rotate_and_every_reported_frame_survives_the_normal_codec()
    {
        using var network = Network();
        var names = Enumerable
            .Range(0, PeerExchanges.CaseCount)
            .Select(PeerExchanges.CaseName)
            .ToArray();
        Assert.Equal(PeerExchanges.CaseCount, names.Distinct(StringComparer.Ordinal).Count());

        var reporters = new HashSet<string>(StringComparer.Ordinal);
        for (var round = 0; round < PeerExchanges.CaseCount; round++)
        {
            var first = Run(network, round);
            Assert.Equal(Describe(first), Describe(Run(network, round)));
            foreach (var hearing in first)
            {
                var packet = Decode(hearing);
                Assert.True(packet.IsSupportedVersion);
                Assert.True(packet.IsSupportedPathWidth);
                Assert.InRange(packet.Payload.Length, 1, PacketCodec.MaximumPayloadLength);
                reporters.Add(hearing.ObserverId);
            }
        }

        Assert.Equal(4, reporters.Count);
        Assert.Contains("sender", reporters);
        Assert.Contains("listener", reporters);
        Assert.Contains("relay", reporters);
        Assert.Contains("backup", reporters);
    }

    [Fact]
    public void A_flooded_request_is_followed_by_a_path_return_and_a_direct_response()
    {
        using var network = Network();
        var hearings = Run(network, 0);

        var requestHearing = Heard(hearings, "listener", PacketType.Request)
            .MinBy(hearing => hearing.HeardAt)!;
        var request = Decode(requestHearing);
        Assert.Equal(RouteType.Flood, request.RouteType);
        Assert.NotEqual(0, request.PathCount);
        AssertHashes(network, request, destination: "listener", source: "sender");
        AssertPathUsesRepeaters(network, request);
        var requestPlaintext = Open(request, 2);
        Assert.Equal(
            (uint)At(0).ToUnixTimeSeconds(),
            BinaryPrimitives.ReadUInt32LittleEndian(requestPlaintext)
        );
        Assert.Contains(
            "status/0/request",
            Encoding.UTF8.GetString(requestPlaintext),
            StringComparison.Ordinal
        );

        var pathReturn = Assert.Single(Payloads(hearings, "sender", PacketType.Path));
        Assert.Equal(RouteType.Flood, pathReturn.RouteType);
        AssertHashes(network, pathReturn, destination: "sender", source: "listener");
        var body = ReadPathBody(Open(pathReturn, 2));
        Assert.Equal(request.Path.ToArray(), body.Path);
        Assert.Equal(request.PathWidth, body.Width);
        Assert.Equal(PacketType.Response, body.ExtraType);
        Assert.Equal(
            (uint)At(0).ToUnixTimeSeconds(),
            BinaryPrimitives.ReadUInt32LittleEndian(body.Extra)
        );
        Assert.Contains(
            "status/0/ok",
            Encoding.UTF8.GetString(body.Extra),
            StringComparison.Ordinal
        );

        var response = Assert.Single(Payloads(hearings, "sender", PacketType.Response));
        Assert.Equal(RouteType.Direct, response.RouteType);
        Assert.Equal(0, response.PathCount);
        AssertHashes(network, response, destination: "sender", source: "listener");
        Assert.Contains(
            "status/0/ok",
            Encoding.UTF8.GetString(Open(response, 2)),
            StringComparison.Ordinal
        );

        var requestHeardAt = Heard(hearings, "listener", PacketType.Request).Min(h => h.HeardAt);
        var responseHeardAt = Heard(hearings, "sender", PacketType.Response).Min(h => h.HeardAt);
        Assert.True(responseHeardAt - requestHeardAt >= Duration.FromMilliseconds(500));
    }

    [Fact]
    public void A_delivered_request_without_an_answer_produces_no_response()
    {
        using var network = Network();
        var hearings = Run(network, 1);

        Assert.Single(Payloads(hearings, "listener", PacketType.Request));
        Assert.Empty(All(hearings, PacketType.Response));
        Assert.Empty(All(hearings, PacketType.Path));
        Assert.Empty(All(hearings, PacketType.Ack));
    }

    [Fact]
    public void A_direct_response_can_be_delayed()
    {
        using var network = Network();
        var hearings = Run(network, 2);

        var request = Assert.Single(Payloads(hearings, "listener", PacketType.Request));
        Assert.Equal(RouteType.Direct, request.RouteType);
        Assert.Equal(0, request.PathCount);
        var response = Assert.Single(Payloads(hearings, "sender", PacketType.Response));
        Assert.Equal(RouteType.Direct, response.RouteType);

        var requestHeardAt = Heard(hearings, "listener", PacketType.Request).Min(h => h.HeardAt);
        var responseHeardAt = Heard(hearings, "sender", PacketType.Response).Min(h => h.HeardAt);
        Assert.True(responseHeardAt - requestHeardAt >= Duration.FromMilliseconds(850));
    }

    [Fact]
    public void A_retry_uses_a_fresh_route_and_only_the_delivered_request_is_answered()
    {
        using var network = Network();
        var hearings = Run(network, 3);

        var relayRequests = Packets(hearings, "relay", PacketType.Request);
        Assert.Equal(2, relayRequests.Length);
        Assert.Single(relayRequests.Select(packet => PayloadKey(packet)).Distinct());
        Assert.Contains(relayRequests, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "listener").AsSpan())
        );
        Assert.Contains(relayRequests, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "relay").AsSpan())
        );

        var delivered = Assert.Single(Payloads(hearings, "listener", PacketType.Request));
        Assert.Equal(0, delivered.PathCount);
        Assert.Equal(relayRequests[0].Payload.ToArray(), delivered.Payload.ToArray());
        Assert.Single(Payloads(hearings, "sender", PacketType.Response));
    }

    [Fact]
    public void An_anonymous_request_is_answered_directly_with_the_known_synthetic_pair()
    {
        using var network = Network();
        var hearings = Run(network, 4);

        var request = Assert.Single(Payloads(hearings, "listener", PacketType.AnonymousRequest));
        Assert.Equal(RouteType.Flood, request.RouteType);
        Assert.Equal(Hash(network, "listener"), request.Payload[0]);
        Assert.Equal(Key(network, "sender").ToArray(), request.Payload.AsSpan(1, 32).ToArray());
        var plaintext = Open(request, 33);
        Assert.Contains(
            "status/4/request",
            Encoding.UTF8.GetString(plaintext),
            StringComparison.Ordinal
        );

        var response = Assert.Single(Payloads(hearings, "sender", PacketType.Response));
        Assert.Equal(RouteType.Direct, response.RouteType);
        Assert.Equal(0, response.PathCount);
        Assert.Contains(
            "status/4/ok",
            Encoding.UTF8.GetString(Open(response, 2)),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_scoped_direct_request_keeps_its_transport_codes_across_hops()
    {
        using var network = Network();
        var hearings = Run(network, 5);

        var atRelay = Assert.Single(Packets(hearings, "relay", PacketType.Request));
        Assert.Equal(RouteType.TransportDirect, atRelay.RouteType);
        Assert.Equal(1, atRelay.PathCount);
        Assert.True(FirstSlot(atRelay).AsSpan().SequenceEqual(Prefix(network, "relay").AsSpan()));
        Assert.Equal(4, atRelay.TransportCodes.Length);
        Assert.Equal(
            PeerPackets
                .TransportCodes(PacketType.Request, "#lt", atRelay.Payload.AsSpan())
                .ToArray(),
            atRelay.TransportCodes.ToArray()
        );

        var atListener = Assert.Single(Packets(hearings, "listener", PacketType.Request));
        Assert.Equal(RouteType.TransportDirect, atListener.RouteType);
        Assert.Equal(0, atListener.PathCount);
        Assert.Equal(atRelay.TransportCodes.ToArray(), atListener.TransportCodes.ToArray());
        Assert.Equal(atRelay.Payload.ToArray(), atListener.Payload.ToArray());

        var response = Assert.Single(Payloads(hearings, "sender", PacketType.Response));
        Assert.Equal(RouteType.TransportDirect, response.RouteType);
        Assert.Equal(0, response.PathCount);
        Assert.Equal(
            PeerPackets
                .TransportCodes(PacketType.Response, "#lt", response.Payload.AsSpan())
                .ToArray(),
            response.TransportCodes.ToArray()
        );
    }

    [Fact]
    public void A_route_change_replaces_the_direct_path_for_requests_and_responses()
    {
        using var network = Network();
        var hearings = Run(network, 6);

        var requests = Payloads(hearings, "listener", PacketType.Request);
        Assert.Equal(2, requests.Length);
        Assert.All(requests, packet => Assert.Equal(0, packet.PathCount));

        var announcements = Payloads(hearings, "listener", PacketType.Path);
        Assert.Equal(2, announcements.Length);
        Assert.Contains(announcements, packet =>
            ReadPathBody(Open(packet, 2))
                .Path.AsSpan()
                .SequenceEqual(Prefix(network, "relay").AsSpan())
        );
        Assert.Contains(announcements, packet =>
            ReadPathBody(Open(packet, 2))
                .Path.AsSpan()
                .SequenceEqual(Prefix(network, "backup").AsSpan())
        );

        var firstHopResponses = FirstHopFrames(hearings, PacketType.Response);
        Assert.Equal(2, firstHopResponses.Length);
        Assert.Contains(firstHopResponses, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "relay").AsSpan())
        );
        Assert.Contains(firstHopResponses, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "backup").AsSpan())
        );
    }

    [Fact]
    public void A_direct_text_message_is_acknowledged_from_the_delivered_payload()
    {
        using var network = Network();
        var hearings = Run(network, 7);

        var text = Assert.Single(Payloads(hearings, "listener", PacketType.Text));
        Assert.Equal(RouteType.Direct, text.RouteType);
        Assert.Equal(0, text.PathCount);
        AssertHashes(network, text, destination: "listener", source: "sender");
        var plaintext = Open(text, 2);
        var senderKey = Key(network, "sender");
        var expected = PeerPackets.TextAckChecksum(plaintext, senderKey.AsSpan()).ToArray();

        var ack = Assert.Single(Payloads(hearings, "sender", PacketType.Ack));
        Assert.Equal(4, ack.Payload.Length);
        Assert.Equal(expected, ack.Payload.ToArray());
        Assert.Empty(All(hearings, PacketType.Path));

        var textHeardAt = Heard(hearings, "listener", PacketType.Text).Min(h => h.HeardAt);
        var ackHeardAt = Heard(hearings, "sender", PacketType.Ack).Min(h => h.HeardAt);
        Assert.True(ackHeardAt - textHeardAt >= Duration.FromMilliseconds(150));
    }

    [Fact]
    public void A_text_message_that_never_reaches_the_listener_is_never_acknowledged()
    {
        using var network = Network();
        var hearings = Run(network, 8);

        Assert.Empty(Payloads(hearings, "listener", PacketType.Text));
        Assert.Empty(All(hearings, PacketType.Ack));
        Assert.Empty(All(hearings, PacketType.Path));

        var heardAtRelay = Assert.Single(Packets(hearings, "relay", PacketType.Text));
        Assert.Equal(1, heardAtRelay.PathCount);
        Assert.True(
            FirstSlot(heardAtRelay).AsSpan().SequenceEqual(Prefix(network, "listener").AsSpan())
        );
    }

    [Fact]
    public void An_acknowledgment_can_be_delayed()
    {
        using var network = Network();
        var hearings = Run(network, 9);

        var text = Assert.Single(Payloads(hearings, "listener", PacketType.Text));
        var ack = Assert.Single(Payloads(hearings, "sender", PacketType.Ack));
        Assert.Equal(
            PeerPackets.TextAckChecksum(Open(text, 2), Key(network, "sender").AsSpan()).ToArray(),
            ack.Payload.ToArray()
        );

        var textHeardAt = Heard(hearings, "listener", PacketType.Text).Min(h => h.HeardAt);
        var ackHeardAt = Heard(hearings, "sender", PacketType.Ack).Min(h => h.HeardAt);
        Assert.True(ackHeardAt - textHeardAt >= Duration.FromMilliseconds(1_000));
    }

    [Fact]
    public void An_application_retry_changes_the_attempt_and_only_the_delivered_attempt_is_acked()
    {
        using var network = Network();
        var hearings = Run(network, 10);

        var texts = All(hearings, PacketType.Text);
        Assert.Equal(2, texts.Length);
        var plaintexts = texts
            .Select(packet => Open(packet, 2))
            .OrderBy(bytes => bytes[4])
            .ToArray();
        Assert.Equal(0, plaintexts[0][4]);
        Assert.Equal(1, plaintexts[1][4]);
        Assert.Equal(
            BinaryPrimitives.ReadUInt32LittleEndian(plaintexts[0]),
            BinaryPrimitives.ReadUInt32LittleEndian(plaintexts[1])
        );
        Assert.Equal(ReadText(plaintexts[0]), ReadText(plaintexts[1]));

        var delivered = Assert.Single(Payloads(hearings, "listener", PacketType.Text));
        Assert.Equal(1, Open(delivered, 2)[4]);
        var senderKey = Key(network, "sender");
        var firstChecksum = PeerPackets
            .TextAckChecksum(plaintexts[0], senderKey.AsSpan())
            .ToArray();
        var retryChecksum = PeerPackets
            .TextAckChecksum(plaintexts[1], senderKey.AsSpan())
            .ToArray();
        Assert.NotEqual(firstChecksum, retryChecksum);

        var ack = Assert.Single(Payloads(hearings, "sender", PacketType.Ack));
        Assert.Equal(retryChecksum, ack.Payload.ToArray());
    }

    [Fact]
    public void A_route_replacement_moves_the_acknowledgment_to_the_backup_repeater()
    {
        using var network = Network();
        var hearings = Run(network, 11);

        var texts = All(hearings, PacketType.Text);
        Assert.Equal(2, texts.Length);
        var senderKey = Key(network, "sender");
        var checksums = texts
            .Select(packet =>
                PeerPackets.TextAckChecksum(Open(packet, 2), senderKey.AsSpan()).ToArray()
            )
            .ToArray();

        var acks = FirstHopFrames(hearings, PacketType.Ack);
        Assert.Equal(2, acks.Length);
        Assert.Contains(acks, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "relay").AsSpan())
        );
        Assert.Contains(acks, packet =>
            FirstSlot(packet).AsSpan().SequenceEqual(Prefix(network, "backup").AsSpan())
        );
        foreach (var ack in acks)
        {
            Assert.Contains(checksums, checksum =>
                checksum.AsSpan().SequenceEqual(ack.Payload.AsSpan())
            );
        }

        var announcements = Payloads(hearings, "listener", PacketType.Path);
        Assert.Equal(2, announcements.Length);
        var paths = announcements.Select(packet => ReadPathBody(Open(packet, 2)).Path).ToArray();
        Assert.Contains(paths, path =>
            path.AsSpan().SequenceEqual(Prefix(network, "relay").AsSpan())
        );
        Assert.Contains(paths, path =>
            path.AsSpan().SequenceEqual(Prefix(network, "backup").AsSpan())
        );
    }

    [Fact]
    public void A_flooded_text_message_returns_its_acknowledgment_inside_a_flooded_path()
    {
        using var network = Network();
        var hearings = Run(network, 12);

        var text = Assert.Single(Payloads(hearings, "listener", PacketType.Text));
        Assert.Equal(RouteType.Flood, text.RouteType);
        Assert.NotEqual(0, text.PathCount);
        var plaintext = Open(text, 2);

        var receptions = Heard(hearings, "listener", PacketType.Text);
        Assert.Equal(2, receptions.Length);
        Assert.Single(receptions.Select(hearing => PayloadKey(Decode(hearing))).Distinct());
        Assert.Equal(
            2,
            receptions.Select(hearing => VariantKey(Decode(hearing))).Distinct().Count()
        );

        var pathReturn = Assert.Single(Payloads(hearings, "sender", PacketType.Path));
        Assert.Equal(RouteType.TransportFlood, pathReturn.RouteType);
        Assert.Equal(
            PeerPackets
                .TransportCodes(PacketType.Path, "#lt", pathReturn.Payload.AsSpan())
                .ToArray(),
            pathReturn.TransportCodes.ToArray()
        );
        var body = ReadPathBody(Open(pathReturn, 2));
        Assert.Equal(text.Path.ToArray(), body.Path);
        Assert.Equal(PacketType.Ack, body.ExtraType);
        Assert.Equal(
            PeerPackets.TextAckChecksum(plaintext, Key(network, "sender").AsSpan()).ToArray(),
            body.Extra.AsSpan(..4).ToArray()
        );
        Assert.Empty(All(hearings, PacketType.Ack));
    }

    [Fact]
    public void Invalid_input_and_a_topology_without_a_route_are_rejected()
    {
        using var network = Network();
        Assert.Throws<ArgumentNullException>(() =>
            PeerExchanges.Run(null!, At(0), new Random(0), 0, CancellationToken.None).ToArray()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PeerExchanges.Run(network, At(0), new Random(0), -1, CancellationToken.None).ToArray()
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PeerExchanges
                .Run(
                    network,
                    Instant.FromUnixTimeSeconds(-1),
                    new Random(0),
                    0,
                    CancellationToken.None
                )
                .ToArray()
        );
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            PeerExchanges.Run(network, At(0), new Random(0), 0, canceled.Token).ToArray()
        );

        using var incomplete = NetworkPacketGenerator.Load(
            new NetworkInventory([
                new("sender", 1.ToString("x64"), "Sender", NodeRole.Client),
                new("relay", 2.ToString("x64"), "Relay", NodeRole.Repeater),
                new("listener", 3.ToString("x64"), "Listener", NodeRole.Client),
            ])
        );
        Assert.Throws<ArgumentException>(() =>
            PeerExchanges.Run(incomplete, At(0), new Random(0), 0, CancellationToken.None).ToArray()
        );

        using var disconnected = NetworkPacketGenerator.Load(
            new NetworkInventory([
                new(
                    "sender",
                    1.ToString("x64"),
                    "Sender",
                    NodeRole.Client,
                    Neighbours: [new("relay")]
                ),
                new(
                    "relay",
                    2.ToString("x64"),
                    "Relay",
                    NodeRole.Repeater,
                    Neighbours: [new("sender")]
                ),
                new(
                    "backup",
                    3.ToString("x64"),
                    "Backup",
                    NodeRole.Repeater,
                    Neighbours: [new("sender"), new("listener")]
                ),
                new(
                    "listener",
                    4.ToString("x64"),
                    "Listener",
                    NodeRole.Client,
                    Neighbours: [new("backup")]
                ),
            ])
        );
        Assert.Throws<InvalidOperationException>(() =>
            PeerExchanges
                .Run(disconnected, At(0), new Random(0), 0, CancellationToken.None)
                .ToArray()
        );
    }

    private static NetworkPacketGenerator Network()
    {
        var observer = new ObserverConfiguration("synthetic", "KUN", "LT", "fixture", "2");
        return NetworkPacketGenerator.Load(
            new NetworkInventory([
                new(
                    "sender",
                    1.ToString("x64"),
                    "Sender",
                    NodeRole.Client,
                    Neighbours: [new("relay", 20), new("backup", 30)],
                    Observer: observer
                ),
                new(
                    "relay",
                    2.ToString("x64"),
                    "Relay",
                    NodeRole.Repeater,
                    Neighbours: [new("sender", 20), new("listener", 20)],
                    Observer: observer
                ),
                new(
                    "backup",
                    3.ToString("x64"),
                    "Backup",
                    NodeRole.Repeater,
                    Neighbours: [new("sender", 30), new("listener", 30)],
                    Observer: observer
                ),
                new(
                    "listener",
                    4.ToString("x64"),
                    "Listener",
                    NodeRole.Client,
                    Neighbours: [new("relay", 20), new("backup", 30)],
                    Observer: observer
                ),
            ])
        );
    }

    private static ImmutableArray<ObserverHearing> Run(NetworkPacketGenerator network, int round) =>
        [
            .. PeerExchanges.Run(
                network,
                At(round),
                new Random(round),
                round,
                CancellationToken.None
            ),
        ];

    private static Instant At(int round) =>
        Instant.FromUnixTimeSeconds(1_760_000_000 + round * 10L);

    private static MeshCorePacket Decode(ObserverHearing hearing)
    {
        Assert.True(
            PacketCodec.TryDecode(hearing.Raw.AsSpan(), out var packet),
            $"Undecodable frame reported by '{hearing.ObserverId}'."
        );
        return packet!;
    }

    private static ImmutableArray<ObserverHearing> Heard(
        ImmutableArray<ObserverHearing> hearings,
        string observer,
        PacketType type
    ) =>
        [
            .. hearings.Where(hearing =>
                hearing.ObserverId == observer && Decode(hearing).PacketType == type
            ),
        ];

    private static ImmutableArray<MeshCorePacket> Packets(
        ImmutableArray<ObserverHearing> hearings,
        string observer,
        PacketType type
    ) => [.. Heard(hearings, observer, type).Select(Decode).DistinctBy(VariantKey)];

    private static ImmutableArray<MeshCorePacket> Payloads(
        ImmutableArray<ObserverHearing> hearings,
        string observer,
        PacketType type
    ) => [.. Heard(hearings, observer, type).Select(Decode).DistinctBy(PayloadKey)];

    private static ImmutableArray<MeshCorePacket> All(
        ImmutableArray<ObserverHearing> hearings,
        PacketType type
    ) =>
        [
            .. hearings
                .Select(Decode)
                .Where(packet => packet.PacketType == type)
                .DistinctBy(PayloadKey),
        ];

    private static ImmutableArray<MeshCorePacket> FirstHopFrames(
        ImmutableArray<ObserverHearing> hearings,
        PacketType type
    ) =>
        [
            .. hearings
                .Where(hearing => hearing.ObserverId is "relay" or "backup")
                .Select(Decode)
                .Where(packet => packet.PacketType == type)
                .DistinctBy(VariantKey),
        ];

    private static byte[] Open(MeshCorePacket packet, int offset)
    {
        Assert.True(
            PeerPackets.TryOpen(
                PeerPackets.SharedSecret("sender", "listener").AsSpan(),
                packet.Payload.AsSpan()[offset..],
                out var plaintext
            ),
            "The synthetic peer payload did not authenticate."
        );
        return plaintext;
    }

    private static (byte[] Path, int Width, PacketType ExtraType, byte[] Extra) ReadPathBody(
        byte[] body
    )
    {
        var encoded = body[0];
        var width = (encoded >> 6) + 1;
        var length = (encoded & 63) * width;
        return (
            body.AsSpan(1, length).ToArray(),
            width,
            (PacketType)body[1 + length],
            body[(2 + length)..]
        );
    }

    private static string ReadText(byte[] plaintext)
    {
        var end = Array.IndexOf(plaintext, (byte)0, 5);
        Assert.True(end > 5, "Synthetic text must be NUL-terminated.");
        return Encoding.UTF8.GetString(plaintext, 5, end - 5);
    }

    private static void AssertHashes(
        NetworkPacketGenerator network,
        MeshCorePacket packet,
        string destination,
        string source
    )
    {
        Assert.True(packet.Payload.Length >= 2);
        Assert.Equal(Hash(network, destination), packet.Payload[0]);
        Assert.Equal(Hash(network, source), packet.Payload[1]);
    }

    private static void AssertPathUsesRepeaters(
        NetworkPacketGenerator network,
        MeshCorePacket packet
    )
    {
        Assert.Equal(0, packet.Path.Length % packet.PathWidth);
        for (var offset = 0; offset < packet.Path.Length; offset += packet.PathWidth)
        {
            var slot = packet.Path.AsSpan(offset, packet.PathWidth);
            Assert.True(
                slot.SequenceEqual(Prefix(network, "relay").AsSpan())
                    || slot.SequenceEqual(Prefix(network, "backup").AsSpan()),
                "A flood path may only contain repeater prefixes."
            );
        }
    }

    private static ImmutableArray<byte> FirstSlot(MeshCorePacket packet) =>
        [.. packet.Path.AsSpan(..packet.PathWidth)];

    private static ImmutableArray<byte> Prefix(NetworkPacketGenerator network, string id) =>
        [.. Key(network, id).AsSpan(..PeerExchanges.PathWidth)];

    private static ImmutableArray<byte> Key(NetworkPacketGenerator network, string id) =>
        network.Observers.Single(observer => observer.Id == id).PublicKey;

    private static byte Hash(NetworkPacketGenerator network, string id) => Key(network, id)[0];

    private static string PayloadKey(MeshCorePacket packet) =>
        Convert.ToHexStringLower(packet.Payload.AsSpan());

    private static string VariantKey(MeshCorePacket packet) =>
        $"{PayloadKey(packet)}:{Convert.ToHexStringLower(packet.Path.AsSpan())}";

    private static string Describe(IEnumerable<ObserverHearing> hearings) =>
        string.Join(
            '\n',
            hearings.Select(hearing =>
                $"{hearing.ObserverId}|{hearing.HeardAt}|{hearing.Rssi}|{hearing.Snr}|"
                + $"{hearing.PublishDelayMilliseconds}|{Convert.ToHexStringLower(hearing.Raw.AsSpan())}"
            )
        );
}
