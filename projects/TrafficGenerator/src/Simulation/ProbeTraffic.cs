using System.Buffers.Binary;
using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Control;
using Pulsas.MeshCore.Payloads.Multipart;

namespace Pulsas.TrafficGenerator.Simulation;

// Synthetic CONTROL discovery, TRACE and MULTIPART probes for the four-node probe topology.
// MeshCore codecs own the encoded payloads; TRACE has no codec yet, so its documented wire
// layout is encoded locally. TRACE progress is never treated as ordinary hop evidence.
// Truncated and structurally invalid frames belong to the fault scenario, not this probe.
public static class ProbeTraffic
{
    private const string SenderId = "sender";
    private const string RelayId = "relay";
    private const string BackupId = "backup";
    private const string ListenerId = "listener";

    // TRACE route prefixes are two bytes, matching MeshCore's path hash size flag.
    private const int PrefixWidth = 2;
    private const int TracePathHashShift = 1;
    private const int DiscoveryResponseDelayMilliseconds = 25;

    public static IEnumerable<ObserverHearing> Run(
        NetworkPacketGenerator network,
        Instant at,
        Random random,
        int round,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentOutOfRangeException.ThrowIfNegative(round);
        if (
            at < Instant.FromUnixTimeSeconds(0)
            || at >= Instant.FromUnixTimeSeconds((long)uint.MaxValue + 1)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                "Probe traffic timestamps must fit an unsigned Unix-second value."
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        _ = network.Node(SenderId);
        _ = network.Node(RelayId);
        _ = network.Node(BackupId);
        _ = network.Node(ListenerId);

        var caseIndex = round / 3;
        var hearings = (round % 3) switch
        {
            0 => Discovery(network, at, random, round, caseIndex, cancellationToken),
            1 => Trace(network, at, random, round, caseIndex, cancellationToken),
            _ => Multipart(network, at, random, round, caseIndex, cancellationToken),
        };
        return hearings.OrderBy(hearing => hearing.HeardAt).ToImmutableArray();
    }

    private static ImmutableArray<ObserverHearing> Discovery(
        NetworkPacketGenerator network,
        Instant at,
        Random random,
        int round,
        int caseIndex,
        CancellationToken cancellationToken
    )
    {
        var variant = caseIndex % 3;
        var prefixOnly = variant == 1;
        var requestCount = variant == 2 ? 3 : 1;
        var since = variant switch
        {
            1 => Since(at, Duration.FromMinutes(2)),
            2 => Since(at, Duration.FromHours(1)),
            _ => (uint?)null,
        };
        var roleFilter = variant switch
        {
            0 => (byte)(1 << (int)NodeRole.Repeater),
            1 => (byte)((1 << (int)NodeRole.Repeater) | (1 << (int)NodeRole.Client)),
            _ => (byte)(
                (1 << (int)NodeRole.Repeater)
                | (1 << (int)NodeRole.RoomServer)
                | (1 << (int)NodeRole.Sensor)
            ),
        };
        var responders = Responders(network, roleFilter);
        var hearings = ImmutableArray.CreateBuilder<ObserverHearing>();
        for (var index = 0; index < requestCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tag = NextUInt32(random);
            var request = DiscoveryRequest(tag, roleFilter, prefixOnly, since);
            var requestAt = at.Plus(Duration.FromMilliseconds(index * 150L));
            var heard = network.Transmit(
                SenderId,
                request,
                requestAt,
                random,
                round,
                cancellationToken
            );
            hearings.AddRange(heard);

            var trace = network.LastTrace;
            foreach (var responder in responders)
            {
                var reception = trace.FirstOrDefault(entry => entry.ReceiverId == responder.Id);
                if (reception is null)
                {
                    continue;
                }

                var response = DiscoveryResponse(
                    tag,
                    responder,
                    reception.Snr,
                    prefixOnly,
                    network.Identity(responder.Id).PublicKey
                );
                var responseAt = reception.HeardAt.Plus(
                    Duration.FromMilliseconds(DiscoveryResponseDelayMilliseconds)
                );
                hearings.AddRange(
                    network.Transmit(
                        responder.Id,
                        response,
                        responseAt,
                        random,
                        round,
                        cancellationToken
                    )
                );
            }
        }

        return hearings.ToImmutable();
    }

    private static ImmutableArray<ObserverHearing> Trace(
        NetworkPacketGenerator network,
        Instant at,
        Random random,
        int round,
        int caseIndex,
        CancellationToken cancellationToken
    )
    {
        var route = (caseIndex % 4) switch
        {
            0 => ImmutableArray.Create(Hop(network, RelayId)),
            1 => ImmutableArray.Create(Hop(network, BackupId)),
            2 => ImmutableArray.Create(Hop(network, RelayId), Hop(network, BackupId)),
            _ => ImmutableArray.Create(new TraceHop(null, UnknownPrefix(network))),
        };
        var tag = NextUInt32(random);
        var authCode = NextUInt32(random);
        var routeBytes = route.SelectMany(hop => hop.Prefix).ToImmutableArray();
        var progress = ImmutableArray.CreateBuilder<byte>();
        var hearings = ImmutableArray.CreateBuilder<ObserverHearing>();
        var transmitter = SenderId;

        for (var index = 0; index < route.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var packet = TracePacket(
                tag,
                authCode,
                routeBytes.AsSpan(),
                progress.ToImmutable().AsSpan()
            );
            var heard = network.Transmit(transmitter, packet, at, random, round, cancellationToken);
            hearings.AddRange(heard);

            var hop = route[index];
            if (hop.NodeId is null)
            {
                break;
            }

            var arrival = network.LastTrace.FirstOrDefault(entry => entry.ReceiverId == hop.NodeId);
            if (arrival is null || !network.Node(hop.NodeId).Forwarding)
            {
                break;
            }

            at = arrival.HeardAt;
            progress.Add(QuantizeSnr(arrival.Snr));
            transmitter = hop.NodeId;

            if (index == route.Length - 1)
            {
                // The last requested route node retransmits the completed trace so the
                // terminus observes every accumulated SNR byte.
                var completed = TracePacket(
                    tag,
                    authCode,
                    routeBytes.AsSpan(),
                    progress.ToImmutable().AsSpan()
                );
                hearings.AddRange(
                    network.Transmit(transmitter, completed, at, random, round, cancellationToken)
                );
            }
        }

        return hearings.ToImmutable();
    }

    private static ImmutableArray<ObserverHearing> Multipart(
        NetworkPacketGenerator network,
        Instant at,
        Random random,
        int round,
        int caseIndex,
        CancellationToken cancellationToken
    )
    {
        // BaseChatMesh::sendAckTo sends a MULTIPART copy before the ordinary ACK.
        // Use direct neighbours: neither endpoint belongs in the repeater path.
        var sender = caseIndex % 2 == 0 ? RelayId : BackupId;
        var key = network.Identity(sender).PublicKey;
        var text = PeerPackets.Text((uint)at.ToUnixTimeSeconds(), 0, $"Radio check {round}");
        var message = PeerPackets.Datagram(
            PacketType.Text,
            RouteType.Direct,
            network.Identity(ListenerId).PublicKey[0],
            key[0],
            PeerPackets
                .Seal(PeerPackets.SharedSecret(sender, ListenerId).AsSpan(), text.AsSpan())
                .AsSpan()
        );
        var heard = network.Transmit(sender, message, at, random, round, cancellationToken);
        var delivery = network.LastTrace.FirstOrDefault(entry => entry.ReceiverId == ListenerId);
        if (delivery is null)
        {
            return heard;
        }
        var checksum = PeerPackets.TextAckChecksum(text.AsSpan(), key.AsSpan());
        var ack = PeerPackets.Ack(checksum.AsSpan(), RouteType.Direct);
        var extra = MultipartCodec
            .Encode(new MultipartPayload(1, PacketType.Ack, ack.Payload))
            .Match(
                left: error =>
                    throw new InvalidOperationException(
                        $"Invalid synthetic MULTIPART: {error.Kind}."
                    ),
                right: bytes => bytes
            );
        var first = delivery.HeardAt + Duration.FromMilliseconds(200);
        return
        [
            .. heard,
            .. network.Transmit(
                ListenerId,
                PacketCodec.Create(RouteType.Direct, PacketType.Multipart, extra),
                first,
                random,
                round,
                cancellationToken
            ),
            .. network.Transmit(
                ListenerId,
                ack,
                first + Duration.FromMilliseconds(300),
                random,
                round,
                cancellationToken
            ),
        ];
    }

    private static ImmutableArray<NetworkNode> Responders(
        NetworkPacketGenerator network,
        byte roleFilter
    ) =>
        [
            .. network
                .Node(SenderId)
                .Neighbours.Select(neighbour => network.Node(neighbour.NodeId))
                .Where(node => node.Forwarding && (roleFilter & (1 << (int)node.Role)) != 0),
        ];

    private static MeshCorePacket DiscoveryRequest(
        uint tag,
        byte roleFilter,
        bool prefixOnly,
        uint? since
    )
    {
        var body = ImmutableArray.CreateBuilder<byte>();
        body.Add(roleFilter);
        AddUInt32(body, tag);
        if (since is { } modifiedSince)
        {
            AddUInt32(body, modifiedSince);
        }

        var subtype = (ControlSubtype)(0x80 | (prefixOnly ? 1 : 0));
        return ControlPacket(subtype, body.ToImmutable());
    }

    private static MeshCorePacket DiscoveryResponse(
        uint tag,
        NetworkNode responder,
        double? snr,
        bool prefixOnly,
        ImmutableArray<byte> key
    )
    {
        var body = ImmutableArray.CreateBuilder<byte>();
        body.Add(QuantizeSnr(snr));
        AddUInt32(body, tag);
        var keyLength = prefixOnly ? 8 : key.Length;
        for (var index = 0; index < keyLength; index++)
        {
            body.Add(key[index]);
        }

        var subtype = (ControlSubtype)(0x90 | (byte)responder.Role);
        return ControlPacket(subtype, body.ToImmutable());
    }

    private static MeshCorePacket ControlPacket(
        ControlSubtype subtype,
        ImmutableArray<byte> body
    ) =>
        PacketCodec.Create(
            RouteType.Direct,
            PacketType.Control,
            ControlCodec
                .Encode(new(subtype, body))
                .Match(
                    left: error =>
                        throw new InvalidOperationException(
                            $"Invalid synthetic CONTROL: {error.Kind}."
                        ),
                    right: bytes => bytes
                )
        );

    private static MeshCorePacket TracePacket(
        uint tag,
        uint authCode,
        ReadOnlySpan<byte> route,
        ReadOnlySpan<byte> progress
    )
    {
        var payload = new byte[9 + route.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, tag);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), authCode);
        payload[8] = TracePathHashShift;
        route.CopyTo(payload.AsSpan(9));
        return PacketCodec.Create(
            RouteType.Direct,
            PacketType.Trace,
            payload,
            progress,
            pathWidth: 1
        );
    }

    private static TraceHop Hop(NetworkPacketGenerator network, string id) =>
        new(id, Prefix(network, id));

    private static ImmutableArray<byte> Prefix(NetworkPacketGenerator network, string id) =>
        [.. network.Identity(id).PublicKey.AsSpan(..PrefixWidth)];

    private static ImmutableArray<byte> UnknownPrefix(NetworkPacketGenerator network)
    {
        var used = network
            .Observers.Select(observer =>
                Convert.ToHexString(observer.PublicKey.AsSpan(..PrefixWidth))
            )
            .ToHashSet(StringComparer.Ordinal);
        for (var value = 0; value <= ushort.MaxValue; value++)
        {
            var candidate = new byte[PrefixWidth];
            BinaryPrimitives.WriteUInt16LittleEndian(candidate, (ushort)value);
            if (!used.Contains(Convert.ToHexString(candidate)))
            {
                return [.. candidate];
            }
        }

        throw new InvalidOperationException("No unused probe route prefix is available.");
    }

    private static uint Since(Instant at, Duration age)
    {
        var value = at - age;
        return value < Instant.FromUnixTimeSeconds(0) ? 0u : (uint)value.ToUnixTimeSeconds();
    }

    private static byte QuantizeSnr(double? snr)
    {
        var scaled = Math.Clamp((snr ?? 0) * 4, sbyte.MinValue, sbyte.MaxValue);
        return unchecked((byte)(sbyte)scaled);
    }

    private static uint NextUInt32(Random random) =>
        (uint)random.NextInt64(0, (long)uint.MaxValue + 1);

    private static void AddUInt32(ImmutableArray<byte>.Builder body, uint value)
    {
        body.Add((byte)value);
        body.Add((byte)(value >> 8));
        body.Add((byte)(value >> 16));
        body.Add((byte)(value >> 24));
    }

    private record TraceHop(string? NodeId, ImmutableArray<byte> Prefix);
}
