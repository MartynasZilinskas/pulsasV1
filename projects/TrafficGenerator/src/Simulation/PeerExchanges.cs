using System.Collections.Immutable;
using System.Text;
using NodaTime;
using Pulsas.MeshCore.Packets;

namespace Pulsas.TrafficGenerator.Simulation;

// One synthetic peer exchange per round. Cases rotate so a normal ingestion run sees
// requests, responses, path discovery, anonymous requests, direct messages, acknowledgments,
// retries and route changes. The supplied inventory is expected to contain symmetric links
// between 'sender'/'listener' and the 'relay'/'backup' repeaters.
public static class PeerExchanges
{
    public const int PathWidth = 2;
    public const int CaseCount = 13;

    private const string SenderId = "sender";
    private const string ListenerId = "listener";
    private const string RelayId = "relay";
    private const string BackupId = "backup";
    private const string Scope = "#lt";

    private static readonly ImmutableArray<string> Texts =
    [
        "Labas rytas! Quiet check-in from the river path.",
        "Signal report 5 by 9 near the old town.",
        "Ąžuolas, Rūta ir Živilė susitinka prie upės.",
        "Ping. Awaiting a reply.",
        "Busy evening: three groups checked in at once.",
        "Map pin dropped near the bridge repeater.",
        "The river path is clear and the bridge repeater is up.",
        "Trumpas pranešimas: viskas tvarkoje.",
        "Listening on the public channel.",
        "Long check-in: the river path is clear, the bridge repeater is up, and the group is still chatting.",
        "Retry after a quiet minute.",
        "Route moved to the backup repeater.",
        "Signal report 5 by 9. 🦗",
    ];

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
                "Peer timestamps must fit an unsigned Unix-second value."
            );
        }

        cancellationToken.ThrowIfCancellationRequested();
        Require(network, SenderId);
        Require(network, ListenerId);
        Require(network, RelayId);
        Require(network, BackupId);
        var forward = Route(network, SenderId, ListenerId);
        var reverse = Route(network, ListenerId, SenderId);
        var exchange = new Exchange(network, at, random, round, cancellationToken);
        return (round % CaseCount) switch
        {
            0 => RequestResponse(exchange, reverse),
            1 => RequestWithoutResponse(exchange),
            2 => DelayedResponse(exchange, forward, reverse),
            3 => RequestRetry(exchange, forward, reverse),
            4 => AnonymousRequest(exchange, reverse),
            5 => ScopedDirect(exchange, forward, reverse),
            6 => RequestRouteChange(exchange, forward, reverse),
            7 => TextWithAck(exchange, forward, reverse, 200),
            8 => TextWithoutDelivery(exchange, reverse),
            9 => TextWithAck(exchange, forward, reverse, 1_500),
            10 => TextRetry(exchange, forward, reverse),
            11 => TextRouteReplacement(exchange, forward, reverse),
            12 => TextFloodFallback(exchange),
            _ => throw new InvalidOperationException("Unknown peer exchange case."),
        };
    }

    public static string CaseName(int round)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(round);
        return (round % CaseCount) switch
        {
            0 => "request-response",
            1 => "request-without-response",
            2 => "delayed-response",
            3 => "request-retry",
            4 => "anonymous-request",
            5 => "scoped-direct",
            6 => "request-route-change",
            7 => "text-with-ack",
            8 => "text-without-delivery",
            9 => "delayed-ack",
            10 => "text-retry",
            11 => "text-route-replacement",
            12 => "text-flood-fallback",
            _ => throw new InvalidOperationException("Unknown peer exchange case."),
        };
    }

    private static ImmutableArray<ObserverHearing> RequestResponse(
        Exchange exchange,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var request = exchange.Datagram(
            PacketType.Request,
            RouteType.Flood,
            SenderId,
            ListenerId,
            RequestBody(timestamp, exchange.Round)
        );
        var heard = exchange.Send(SenderId, request, 0);
        if (Delivery(heard, ListenerId, request) is not { } observed)
        {
            return exchange.Result;
        }

        // The flooded request reveals the route back to the listener. The path return carries
        // the route and the response body, so the next response can travel directly.
        var responseBody = ResponseBody(timestamp, exchange.Round);
        var pathBody = PeerPackets.PathBody(
            observed.PathWidth,
            observed.Path.AsSpan(),
            PacketType.Response,
            responseBody.AsSpan()
        );
        exchange.Send(
            ListenerId,
            exchange.Datagram(PacketType.Path, RouteType.Flood, ListenerId, SenderId, pathBody),
            300
        );
        exchange.Send(
            ListenerId,
            exchange.Datagram(
                PacketType.Response,
                RouteType.Direct,
                ListenerId,
                SenderId,
                responseBody,
                exchange.HopsPath(reverse)
            ),
            600
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> RequestWithoutResponse(Exchange exchange)
    {
        exchange.Send(
            SenderId,
            exchange.Datagram(
                PacketType.Request,
                RouteType.Flood,
                SenderId,
                ListenerId,
                RequestBody(exchange.Timestamp, exchange.Round)
            ),
            0
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> DelayedResponse(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var request = exchange.Datagram(
            PacketType.Request,
            RouteType.Direct,
            SenderId,
            ListenerId,
            RequestBody(timestamp, exchange.Round),
            exchange.HopsPath(forward)
        );
        var heard = exchange.Send(SenderId, request, 0);
        if (Delivery(heard, ListenerId, request) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.Direct,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp, exchange.Round),
                    exchange.HopsPath(reverse)
                ),
                900
            );
        }

        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> RequestRetry(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var requestBody = RequestBody(timestamp, exchange.Round);
        // A stale first hop is heard by the repeaters but forwarded by neither, so the
        // listener never sees this request and no response is invented for it.
        exchange.Send(
            SenderId,
            exchange.Datagram(
                PacketType.Request,
                RouteType.Direct,
                SenderId,
                ListenerId,
                requestBody,
                exchange.HopsPath([ListenerId])
            ),
            0
        );
        var retry = exchange.Datagram(
            PacketType.Request,
            RouteType.Direct,
            SenderId,
            ListenerId,
            requestBody,
            exchange.HopsPath(forward)
        );
        var heard = exchange.Send(SenderId, retry, 700);
        if (Delivery(heard, ListenerId, retry) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.Direct,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp, exchange.Round),
                    exchange.HopsPath(reverse)
                ),
                1_100
            );
        }

        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> AnonymousRequest(
        Exchange exchange,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var request = exchange.Anonymous(
            SenderId,
            ListenerId,
            RequestBody(timestamp, exchange.Round)
        );
        var heard = exchange.Send(SenderId, request, 0);
        if (Delivery(heard, ListenerId, request) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.Direct,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp, exchange.Round),
                    exchange.HopsPath(reverse)
                ),
                400
            );
        }

        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> ScopedDirect(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var request = exchange.Datagram(
            PacketType.Request,
            RouteType.TransportDirect,
            SenderId,
            ListenerId,
            RequestBody(timestamp, exchange.Round),
            exchange.HopsPath(forward),
            scope: Scope
        );
        var heard = exchange.Send(SenderId, request, 0);
        if (Delivery(heard, ListenerId, request) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.TransportDirect,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp, exchange.Round),
                    exchange.HopsPath(reverse),
                    scope: Scope
                ),
                300
            );
        }

        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> RequestRouteChange(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        exchange.SendAnnouncement(exchange.HopsPath(reverse), 0);

        var first = exchange.Datagram(
            PacketType.Request,
            RouteType.Direct,
            SenderId,
            ListenerId,
            RequestBody(timestamp, exchange.Round),
            exchange.HopsPath(forward)
        );
        var firstHeard = exchange.Send(SenderId, first, 200);
        if (Delivery(firstHeard, ListenerId, first) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.Direct,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp, exchange.Round),
                    exchange.HopsPath(reverse)
                ),
                400
            );
        }

        // The listener replaces its stored out path with the backup route.
        exchange.SendAnnouncement(exchange.HopsPath([BackupId]), 600);

        var backupPath = exchange.HopsPath([BackupId]);
        var second = exchange.Datagram(
            PacketType.Request,
            RouteType.Direct,
            SenderId,
            ListenerId,
            RequestBody(timestamp + 1, exchange.Round),
            backupPath
        );
        var secondHeard = exchange.Send(SenderId, second, 800);
        if (Delivery(secondHeard, ListenerId, second) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Datagram(
                    PacketType.Response,
                    RouteType.Direct,
                    ListenerId,
                    SenderId,
                    ResponseBody(timestamp + 1, exchange.Round),
                    backupPath
                ),
                1_100
            );
        }

        return exchange.Result;
    }

    private static void SendText(
        Exchange exchange,
        ImmutableArray<byte> plaintext,
        ImmutableArray<byte> path,
        ImmutableArray<byte> ackPath,
        int messageDelayMilliseconds,
        int acknowledgementDelayMilliseconds
    )
    {
        var message = exchange.Datagram(
            PacketType.Text,
            RouteType.Direct,
            SenderId,
            ListenerId,
            plaintext,
            path
        );
        var heard = exchange.Send(SenderId, message, messageDelayMilliseconds);
        if (Delivery(heard, ListenerId, message) is not null)
        {
            exchange.Send(
                ListenerId,
                exchange.Ack(exchange.Checksum(plaintext), ackPath),
                acknowledgementDelayMilliseconds
            );
        }
    }

    private static ImmutableArray<ObserverHearing> TextWithAck(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse,
        int acknowledgementDelayMilliseconds
    )
    {
        SendText(
            exchange,
            TextBody(exchange.Timestamp, 0, Text(exchange.Round)),
            exchange.HopsPath(forward),
            exchange.HopsPath(reverse),
            messageDelayMilliseconds: 0,
            acknowledgementDelayMilliseconds: acknowledgementDelayMilliseconds
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> TextWithoutDelivery(
        Exchange exchange,
        ImmutableArray<string> reverse
    )
    {
        SendText(
            exchange,
            TextBody(exchange.Timestamp, 0, Text(exchange.Round)),
            exchange.HopsPath([ListenerId]),
            exchange.HopsPath(reverse),
            messageDelayMilliseconds: 0,
            acknowledgementDelayMilliseconds: 0
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> TextRetry(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        var text = Text(exchange.Round);
        SendText(
            exchange,
            TextBody(timestamp, 0, text),
            exchange.HopsPath([ListenerId]),
            exchange.HopsPath(reverse),
            messageDelayMilliseconds: 0,
            acknowledgementDelayMilliseconds: 0
        );

        // The retry is an application retry: same timestamp and text, next attempt flag, so
        // its wire bytes differ from the first transmission instead of repeating a report.
        SendText(
            exchange,
            TextBody(timestamp, 1, text),
            exchange.HopsPath(forward),
            exchange.HopsPath(reverse),
            messageDelayMilliseconds: 700,
            acknowledgementDelayMilliseconds: 900
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> TextRouteReplacement(
        Exchange exchange,
        ImmutableArray<string> forward,
        ImmutableArray<string> reverse
    )
    {
        var timestamp = exchange.Timestamp;
        exchange.SendAnnouncement(exchange.HopsPath(reverse), 0);

        SendText(
            exchange,
            TextBody(timestamp, 0, Text(exchange.Round)),
            exchange.HopsPath(forward),
            exchange.HopsPath(reverse),
            messageDelayMilliseconds: 200,
            acknowledgementDelayMilliseconds: 400
        );

        var backupPath = exchange.HopsPath([BackupId]);
        exchange.SendAnnouncement(backupPath, 600);

        SendText(
            exchange,
            TextBody(timestamp + 1, 0, Text(exchange.Round + 1)),
            backupPath,
            backupPath,
            messageDelayMilliseconds: 800,
            acknowledgementDelayMilliseconds: 1_100
        );
        return exchange.Result;
    }

    private static ImmutableArray<ObserverHearing> TextFloodFallback(Exchange exchange)
    {
        var timestamp = exchange.Timestamp;
        var plaintext = TextBody(timestamp, 0, Text(exchange.Round));
        var message = exchange.Datagram(
            PacketType.Text,
            RouteType.Flood,
            SenderId,
            ListenerId,
            plaintext
        );
        var heard = exchange.Send(SenderId, message, 0);
        if (Delivery(heard, ListenerId, message) is not { } observed)
        {
            return exchange.Result;
        }

        // A flooded text message is acknowledged inside a flooded path return rather than by
        // a standalone ACK packet.
        var pathBody = PeerPackets.PathBody(
            observed.PathWidth,
            observed.Path.AsSpan(),
            PacketType.Ack,
            exchange.Checksum(plaintext).AsSpan()
        );
        exchange.Send(
            ListenerId,
            exchange.Datagram(
                PacketType.Path,
                RouteType.TransportFlood,
                ListenerId,
                SenderId,
                pathBody,
                scope: Scope
            ),
            300
        );
        return exchange.Result;
    }

    private static MeshCorePacket? Delivery(
        ImmutableArray<NetworkTraceEntry> hearings,
        string receiver,
        MeshCorePacket sent
    )
    {
        foreach (var hearing in hearings)
        {
            if (
                hearing.ReceiverId != receiver
                || !PacketCodec.TryDecode(hearing.Raw.AsSpan(), out var heard)
                || heard.PacketType != sent.PacketType
                || !heard.Payload.AsSpan().SequenceEqual(sent.Payload.AsSpan())
            )
            {
                continue;
            }

            if (
                heard.RouteType is RouteType.Direct or RouteType.TransportDirect
                && heard.PathCount != 0
            )
            {
                continue;
            }

            return heard;
        }

        return null;
    }

    private static ImmutableArray<string> Route(
        NetworkPacketGenerator network,
        string from,
        string to
    )
    {
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal) { [from] = null };
        var queue = new Queue<string>([from]);
        while (queue.TryDequeue(out var current))
        {
            if (current == to)
            {
                var nodes = new List<string>();
                for (var step = to; step is not null; step = parents[step])
                {
                    nodes.Add(step);
                }

                nodes.Reverse();
                return [.. nodes.Skip(1).SkipLast(1)];
            }

            foreach (var link in Neighbours(network.Node(current)))
            {
                if (parents.TryAdd(link.NodeId, current))
                {
                    queue.Enqueue(link.NodeId);
                }
            }
        }

        throw new InvalidOperationException(
            $"The network inventory has no route from '{from}' to '{to}'."
        );
    }

    private static IEnumerable<NetworkNeighbour> Neighbours(NetworkNode node) =>
        node.Neighbours.IsDefault ? [] : node.Neighbours;

    private static ImmutableArray<byte> RequestBody(uint timestamp, int round) =>
        PeerPackets.Request(timestamp, Encoding.UTF8.GetBytes($"status/{round}/request"));

    private static ImmutableArray<byte> ResponseBody(uint timestamp, int round) =>
        PeerPackets.Response(timestamp, Encoding.UTF8.GetBytes($"status/{round}/ok"));

    private static ImmutableArray<byte> TextBody(uint timestamp, byte attempt, string text) =>
        PeerPackets.Text(timestamp, attempt, text);

    private static string Text(int round) => Texts[Math.Abs(round) % Texts.Length];

    private static void Require(NetworkPacketGenerator network, string id)
    {
        try
        {
            _ = network.Node(id);
        }
        catch (KeyNotFoundException exception)
        {
            throw new ArgumentException(
                $"A peer exchange requires a '{id}' node in the inventory.",
                nameof(network),
                exception
            );
        }
    }

    private class Exchange(
        NetworkPacketGenerator network,
        Instant at,
        Random random,
        int round,
        CancellationToken cancellationToken
    )
    {
        private readonly ImmutableArray<ObserverHearing>.Builder hearings =
            ImmutableArray.CreateBuilder<ObserverHearing>();

        public NetworkPacketGenerator Network { get; } = network;
        public int Round => round;
        public uint Timestamp => checked((uint)at.ToUnixTimeSeconds());

        public ImmutableArray<ObserverHearing> Result => hearings.ToImmutable();

        public ImmutableArray<NetworkTraceEntry> Send(
            string nodeId,
            MeshCorePacket packet,
            int delayMilliseconds
        )
        {
            var heard = Network.Transmit(
                nodeId,
                packet,
                at + Duration.FromMilliseconds(delayMilliseconds),
                random,
                round,
                cancellationToken
            );
            hearings.AddRange(heard);
            // Radio delivery, not the recipient's MQTT reporting state, drives replies.
            return Network.LastTrace;
        }

        public void SendAnnouncement(ImmutableArray<byte> routeToSender, int delayMilliseconds)
        {
            var body = PeerPackets.PathBody(
                PathWidth,
                routeToSender.AsSpan(),
                PacketType.Response,
                ResponseBody(Timestamp, Round).AsSpan()
            );
            Send(
                SenderId,
                Datagram(
                    PacketType.Path,
                    RouteType.TransportFlood,
                    SenderId,
                    ListenerId,
                    body,
                    scope: Scope
                ),
                delayMilliseconds
            );
        }

        public MeshCorePacket Datagram(
            PacketType type,
            RouteType route,
            string from,
            string to,
            ImmutableArray<byte> plaintext,
            ImmutableArray<byte> path = default,
            int pathWidth = PathWidth,
            string? scope = null
        )
        {
            var sealedPayload = PeerPackets.Seal(
                PeerPackets.SharedSecret(from, to).AsSpan(),
                plaintext.AsSpan()
            );
            var destinationHash = Hash(to);
            var sourceHash = Hash(from);
            var span = path.IsDefault ? default : path.AsSpan();
            if (route is RouteType.TransportFlood or RouteType.TransportDirect)
            {
                var payload = ImmutableArray.CreateBuilder<byte>(2 + sealedPayload.Length);
                payload.Add(destinationHash);
                payload.Add(sourceHash);
                payload.AddRange(sealedPayload);
                var codes = PeerPackets.TransportCodes(
                    type,
                    scope ?? throw new ArgumentException("A scoped route requires a scope."),
                    payload.ToImmutable().AsSpan()
                );
                return PeerPackets.Datagram(
                    type,
                    route,
                    destinationHash,
                    sourceHash,
                    sealedPayload.AsSpan(),
                    span,
                    pathWidth,
                    codes.AsSpan()
                );
            }

            return PeerPackets.Datagram(
                type,
                route,
                destinationHash,
                sourceHash,
                sealedPayload.AsSpan(),
                span,
                pathWidth
            );
        }

        public MeshCorePacket Anonymous(string from, string to, ImmutableArray<byte> plaintext) =>
            PeerPackets.AnonymousRequest(
                Hash(to),
                Network.Identity(from).PublicKey.AsSpan(),
                PeerPackets
                    .Seal(PeerPackets.SharedSecret(from, to).AsSpan(), plaintext.AsSpan())
                    .AsSpan(),
                RouteType.Flood
            );

        public MeshCorePacket Ack(ImmutableArray<byte> checksum, ImmutableArray<byte> path) =>
            PeerPackets.Ack(checksum.AsSpan(), RouteType.Direct, path.AsSpan(), PathWidth);

        public ImmutableArray<byte> Checksum(ImmutableArray<byte> plaintext) =>
            PeerPackets.TextAckChecksum(
                plaintext.AsSpan(),
                Network.Identity(SenderId).PublicKey.AsSpan()
            );

        public ImmutableArray<byte> HopsPath(ImmutableArray<string> hops)
        {
            var path = ImmutableArray.CreateBuilder<byte>(hops.Length * PathWidth);
            foreach (var hop in hops)
            {
                var key = Network.Identity(hop).PublicKey;
                for (var index = 0; index < PathWidth; index++)
                {
                    path.Add(key[index]);
                }
            }

            return path.ToImmutable();
        }

        private byte Hash(string id) => Network.Identity(id).PublicKey[0];
    }
}
