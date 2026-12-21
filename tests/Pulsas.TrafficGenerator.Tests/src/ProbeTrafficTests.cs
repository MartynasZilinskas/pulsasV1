using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Control;
using Pulsas.MeshCore.Payloads.Multipart;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class ProbeTrafficTests
{
    private static readonly Instant At = Instant.FromUnixTimeSeconds(1_760_000_000);

    [Fact]
    public void Run_rotates_the_three_packet_families_across_all_observers()
    {
        using var network = Network();
        var expected = new[] { PacketType.Control, PacketType.Trace, PacketType.Multipart };

        for (var round = 0; round < expected.Length; round++)
        {
            var hearings = ProbeTraffic
                .Run(network, At, new Random(7), round, CancellationToken.None)
                .ToArray();

            Assert.NotEmpty(hearings);
            Assert.Contains(hearings, hearing => Decode(hearing).PacketType == expected[round]);
            Assert.Equal(
                ["backup", "listener", "relay", "sender"],
                hearings
                    .Select(hearing => hearing.ObserverId)
                    .Distinct()
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToArray()
            );
            Assert.True(
                hearings
                    .Zip(hearings.Skip(1))
                    .All(pair => pair.First.HeardAt <= pair.Second.HeardAt)
            );
        }
    }

    [Fact]
    public void Discovery_uses_matching_tags_filters_keys_and_received_signal()
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(11), 0, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        var requestHearings = packets.Where(item => Request(item.Packet) is not null).ToArray();
        Assert.Equal(2, requestHearings.Length);
        var request = requestHearings[0];
        var payload = Request(request.Packet)!;
        Assert.Equal(1 << (int)NodeRole.Repeater, payload.RoleFilter);
        Assert.False(payload.PrefixOnly);
        Assert.Null(payload.Since);
        Assert.Equal(0, requestHearings[0].Packet.PathCount);
        Assert.Equal(RouteType.Direct, requestHearings[0].Packet.RouteType);

        var responseHearings = packets.Where(item => Response(item.Packet) is not null).ToArray();
        Assert.Equal(4, responseHearings.Length);
        var responders = responseHearings
            .Select(item => Convert.ToHexString(Response(item.Packet)!.Key.AsSpan()))
            .Distinct()
            .ToArray();
        Assert.Equal(2, responders.Length);

        foreach (var (hearing, packet) in responseHearings)
        {
            var response = Response(packet)!;
            Assert.Equal(payload.Tag, response.Tag);
            Assert.Equal(NodeRole.Repeater, response.ClaimedRole);
            Assert.False(response.IsKeyPrefix);
            Assert.Equal(32, response.Key.Length);
            Assert.Equal(0, packet.PathCount);

            var responder = network.Observers.Single(observer =>
                response.Key.AsSpan().SequenceEqual(observer.PublicKey.AsSpan())
            );
            var reception = requestHearings.Single(item => item.Hearing.ObserverId == responder.Id);
            Assert.Equal(Quantize(reception.Hearing.Snr), (sbyte)(response.ReportedSnrDb * 4));
        }
    }

    [Fact]
    public void Discovery_prefix_only_responses_use_eight_byte_keys()
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(17), 3, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        var request = packets
            .Select(item => Request(item.Packet))
            .First(request => request is not null)!;
        Assert.True(request.PrefixOnly);
        Assert.True(request.Since.HasValue);
        Assert.Equal(
            (1 << (int)NodeRole.Repeater) | (1 << (int)NodeRole.Client),
            request.RoleFilter
        );

        var responses = packets
            .Select(item => Response(item.Packet))
            .Where(response => response is not null)
            .ToArray();
        Assert.Equal(4, responses.Length);
        Assert.All(responses, response =>
        {
            Assert.True(response!.IsKeyPrefix);
            Assert.Equal(8, response.Key.Length);
            Assert.Equal(request.Tag, response.Tag);
        });
    }

    [Fact]
    public void Discovery_burst_after_reboot_repeats_matching_responses()
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(19), 6, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        var requests = packets.Where(item => Request(item.Packet) is not null).ToArray();
        Assert.Equal(6, requests.Length);
        var tags = requests.Select(item => Request(item.Packet)!.Tag).Distinct().ToArray();
        Assert.Equal(3, tags.Length);
        Assert.All(requests, item =>
        {
            var request = Request(item.Packet)!;
            Assert.True(request.Since.HasValue);
            Assert.Equal(
                (1 << (int)NodeRole.Repeater)
                    | (1 << (int)NodeRole.RoomServer)
                    | (1 << (int)NodeRole.Sensor),
                request.RoleFilter
            );
        });
        Assert.True(
            requests
                .Where(item => item.Hearing.ObserverId == "relay")
                .Zip(requests.Where(item => item.Hearing.ObserverId == "relay").Skip(1))
                .All(pair => pair.First.Hearing.HeardAt < pair.Second.Hearing.HeardAt)
        );

        var responses = packets.Where(item => Response(item.Packet) is not null).ToArray();
        Assert.Equal(12, responses.Length);
        Assert.All(responses, item => Assert.Contains(Response(item.Packet)!.Tag, tags));
    }

    [Theory]
    [InlineData(1, "relay")]
    [InlineData(4, "backup")]
    public void Completed_trace_keeps_requested_route_separate_from_signal_progress(
        int round,
        string repeater
    )
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(23), round, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        var route = Prefix(network, repeater);
        var progressPackets = packets.Where(item => item.Packet.PathCount > 0).ToArray();
        Assert.NotEmpty(progressPackets);
        Assert.All(packets, item =>
        {
            Assert.Equal(PacketType.Trace, item.Packet.PacketType);
            Assert.Equal(route, item.Packet.Payload.AsSpan(9..).ToArray());
            Assert.Equal(1, item.Packet.PathWidth);
        });

        var initial = packets.Single(item =>
            item.Packet.PathCount == 0 && item.Hearing.ObserverId == repeater
        );
        Assert.Equal(2, progressPackets.Length);
        Assert.All(progressPackets, item =>
        {
            Assert.Single(item.Packet.Path);
            Assert.Equal(Quantize(initial.Hearing.Snr), (sbyte)item.Packet.Path[0]);
        });
        Assert.Contains(progressPackets, item => item.Hearing.ObserverId == "listener");
    }

    [Fact]
    public void Trace_partial_progress_stops_before_the_requested_destination()
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(29), 7, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        var route = Prefix(network, "relay").Concat(Prefix(network, "backup")).ToArray();
        Assert.All(packets, item =>
        {
            Assert.Equal(PacketType.Trace, item.Packet.PacketType);
            Assert.Equal(route, item.Packet.Payload.AsSpan(9..).ToArray());
            Assert.InRange(item.Packet.PathCount, 0, 1);
        });

        var progressed = packets.Where(item => item.Packet.PathCount == 1).ToArray();
        Assert.NotEmpty(progressed);
        Assert.All(progressed, item =>
            Assert.Equal(
                Quantize(
                    packets
                        .Single(initial =>
                            initial.Packet.PathCount == 0 && initial.Hearing.ObserverId == "relay"
                        )
                        .Hearing.Snr
                ),
                (sbyte)item.Packet.Path[0]
            )
        );
        Assert.DoesNotContain(packets, item =>
            item.Hearing.ObserverId == "backup" && item.Packet.PathCount > 0
        );
    }

    [Fact]
    public void Trace_unreachable_destination_produces_no_progress()
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(31), 10, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();

        Assert.NotEmpty(packets);
        Assert.All(packets, item => Assert.Equal(0, item.Packet.PathCount));
        var route = packets[0].Packet.Payload.AsSpan(9..).ToArray();
        Assert.Equal(2, route.Length);
        Assert.DoesNotContain(network.Observers, observer =>
            observer.PublicKey.AsSpan(..2).SequenceEqual(route)
        );
        Assert.Contains(packets, item => item.Hearing.ObserverId == "relay");
        Assert.DoesNotContain(packets, item => item.Hearing.ObserverId == "listener");
    }

    [Fact]
    public void Multipart_ack_is_not_sent_when_the_receiver_misses_the_message()
    {
        using var network = Network();
        network.SetState("listener", radio: false);
        var heard = ProbeTraffic.Run(network, At, new Random(37), 2, CancellationToken.None);
        Assert.Equal(PacketType.Text, Decode(Assert.Single(heard)).PacketType);
    }

    [Theory]
    [InlineData(2, "relay")]
    [InlineData(5, "backup")]
    public void Multipart_ack_precedes_the_same_standalone_checksum(int round, string sender)
    {
        using var network = Network();
        var packets = ProbeTraffic
            .Run(network, At, new Random(41), round, CancellationToken.None)
            .Select(hearing => (Hearing: hearing, Packet: Decode(hearing)))
            .ToArray();
        Assert.All(packets, item =>
        {
            Assert.Equal(RouteType.Direct, item.Packet.RouteType);
            Assert.Empty(item.Packet.Path);
        });
        var text = Assert.Single(packets, p => p.Hearing.ObserverId == "listener");
        Assert.Equal(PacketType.Text, text.Packet.PacketType);
        Assert.True(
            PeerPackets.TryOpen(
                PeerPackets.SharedSecret(sender, "listener").AsSpan(),
                text.Packet.Payload.AsSpan(2..),
                out var plaintext
            )
        );
        var key = network.Observers.Single(o => o.Id == sender).PublicKey;
        var expected = PeerPackets.TextAckChecksum(plaintext, key.AsSpan());
        var first = Assert.Single(packets, p =>
            p.Hearing.ObserverId == sender && p.Packet.PacketType == PacketType.Multipart
        );
        var second = Assert.Single(packets, p =>
            p.Hearing.ObserverId == sender && p.Packet.PacketType == PacketType.Ack
        );
        var nested = MultipartOf(first.Packet);
        Assert.Equal(1, nested.Remaining);
        Assert.Equal(PacketType.Ack, nested.PayloadType);
        Assert.Equal(expected.ToArray(), nested.Body.ToArray());
        Assert.Equal(expected.ToArray(), second.Packet.Payload.ToArray());
        Assert.True(first.Hearing.HeardAt > text.Hearing.HeardAt);
        Assert.Equal(
            Duration.FromMilliseconds(300),
            second.Hearing.HeardAt - first.Hearing.HeardAt
        );
    }

    [Fact]
    public void Run_is_deterministic_for_a_seed_and_round()
    {
        using var network = Network();
        var first = ProbeTraffic.Run(network, At, new Random(43), 1, CancellationToken.None);
        var second = ProbeTraffic.Run(network, At, new Random(43), 1, CancellationToken.None);

        Assert.Equal(
            first.Select(hearing =>
                (hearing.ObserverId, Convert.ToHexString(hearing.Raw.AsSpan()), hearing.HeardAt)
            ),
            second.Select(hearing =>
                (hearing.ObserverId, Convert.ToHexString(hearing.Raw.AsSpan()), hearing.HeardAt)
            )
        );
    }

    [Fact]
    public void Run_rejects_invalid_arguments()
    {
        using var network = Network();
        Assert.Throws<ArgumentNullException>(() =>
            ProbeTraffic.Run(null!, At, new Random(1), 0, CancellationToken.None)
        );
        Assert.Throws<ArgumentNullException>(() =>
            ProbeTraffic.Run(network, At, null!, 0, CancellationToken.None)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ProbeTraffic.Run(network, At, new Random(1), -1, CancellationToken.None)
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ProbeTraffic.Run(
                network,
                Instant.FromUnixTimeSeconds(-1),
                new Random(1),
                1,
                CancellationToken.None
            )
        );
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ProbeTraffic.Run(network, At, new Random(1), 0, canceled.Token)
        );
    }

    private static NetworkPacketGenerator Network()
    {
        var observer = new ObserverConfiguration(
            "mqtt://fixture.invalid",
            "TST",
            "LT",
            "fixture",
            "fixture"
        );
        return NetworkPacketGenerator.Load(
            new NetworkInventory([
                new(
                    "sender",
                    Seed(1),
                    "Sender",
                    NodeRole.Client,
                    Neighbours: [new("relay", 10, -60, 10), new("backup", 12, -70, 8)],
                    Observer: observer
                ),
                new(
                    "relay",
                    Seed(2),
                    "Relay",
                    NodeRole.Repeater,
                    Neighbours: [new("sender", 10, -60, 10), new("listener", 14, -72, 7)],
                    Observer: observer
                ),
                new(
                    "backup",
                    Seed(3),
                    "Backup",
                    NodeRole.Repeater,
                    Neighbours: [new("sender", 12, -70, 8), new("listener", 16, -74, 6)],
                    Observer: observer
                ),
                new(
                    "listener",
                    Seed(4),
                    "Listener",
                    NodeRole.Client,
                    Neighbours: [new("relay", 14, -72, 7), new("backup", 16, -74, 6)],
                    Observer: observer
                ),
            ])
        );
    }

    private static string Seed(int value) => value.ToString("x64");

    private static byte[] Prefix(NetworkPacketGenerator network, string id) =>
        [.. network.Observers.Single(observer => observer.Id == id).PublicKey.AsSpan(..2)];

    private static MeshCorePacket Decode(ObserverHearing hearing) =>
        PacketCodec
            .Decode(hearing.Raw.AsSpan())
            .Match(
                left: error => throw new InvalidDataException(error.ToString()),
                right: packet => packet
            );

    private static DiscoveryRequest? Request(MeshCorePacket packet) =>
        packet.PacketType == PacketType.Control
        && ControlCodec.TryDecode(packet.Payload.AsSpan(), out var control)
        && control.Discovery is { } discovery
        && discovery.Value is DiscoveryRequest request
            ? request
            : null;

    private static DiscoveryResponse? Response(MeshCorePacket packet) =>
        packet.PacketType == PacketType.Control
        && ControlCodec.TryDecode(packet.Payload.AsSpan(), out var control)
        && control.Discovery is { } discovery
        && discovery.Value is DiscoveryResponse response
            ? response
            : null;

    private static MultipartPayload MultipartOf(MeshCorePacket packet) =>
        MultipartCodec
            .Decode(packet.Payload.AsSpan())
            .Match(
                left: error => throw new InvalidDataException(error.ToString()),
                right: fragment => fragment
            );

    private static sbyte Quantize(double? snr)
    {
        var scaled = Math.Clamp((snr ?? 0) * 4, sbyte.MinValue, sbyte.MaxValue);
        return (sbyte)scaled;
    }
}
