using System.Collections.Immutable;
using System.Security.Cryptography;
using Funcky.Monads;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;

namespace Pulsas.TrafficGenerator.Simulation;

public class NetworkPacketGenerator : IDisposable
{
    private readonly Dictionary<string, NetworkNode> nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AdvertSigningKey> keys = new(StringComparer.Ordinal);
    private bool disposed;

    private NetworkPacketGenerator() { }

    public ImmutableArray<NetworkObserver> Observers { get; private set; } = [];
    public long OriginEvents { get; private set; }
    public ImmutableArray<NetworkTraceEntry> LastTrace { get; private set; } = [];

    public NetworkNode Node(string id) => nodes[id];

    internal AdvertSigningKey Identity(string id) => keys[id];

    internal void UpdateStation(NetworkNode station) => nodes[station.Id] = station;

    public void SetState(
        string id,
        bool? radio = null,
        bool? forwarding = null,
        bool? reporting = null,
        int? publishDelayMilliseconds = null
    )
    {
        var node = nodes[id];
        ArgumentOutOfRangeException.ThrowIfNegative(publishDelayMilliseconds ?? 0);
        nodes[id] = node with
        {
            Radio = radio ?? node.Radio,
            Forwarding = forwarding ?? node.Forwarding,
            Reporting = reporting ?? node.Reporting,
            PublishDelayMilliseconds = publishDelayMilliseconds ?? node.PublishDelayMilliseconds,
        };
    }

    public static NetworkPacketGenerator Load(string path) => Load(NetworkInventory.Load(path));

    public static NetworkPacketGenerator Load(NetworkInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        if (inventory.Nodes.IsDefault)
        {
            throw new ArgumentException("Inventory nodes must be initialized.", nameof(inventory));
        }

        var generator = new NetworkPacketGenerator();
        try
        {
            var publicKeys = new HashSet<string>(StringComparer.Ordinal);
            var observers = ImmutableArray.CreateBuilder<NetworkObserver>();
            foreach (var node in inventory.Nodes)
            {
                ArgumentNullException.ThrowIfNull(node);
                ArgumentException.ThrowIfNullOrWhiteSpace(node.Id);
                ArgumentException.ThrowIfNullOrWhiteSpace(node.Name);
                ArgumentOutOfRangeException.ThrowIfNegative(node.PublishDelayMilliseconds);
                if (!Enum.IsDefined(node.Role))
                {
                    throw new ArgumentException(
                        $"Invalid advertised role for '{node.Id}'.",
                        nameof(inventory)
                    );
                }

                if (!generator.nodes.TryAdd(node.Id, node))
                {
                    throw new ArgumentException(
                        $"Duplicate node ID '{node.Id}'.",
                        nameof(inventory)
                    );
                }

                _ = EncodeAppData(node).Match(left: error => throw error, right: bytes => bytes);
                if (
                    node.LatitudeMicrodegrees is < -90_000_000 or > 90_000_000
                    || node.LongitudeMicrodegrees is < -180_000_000 or > 180_000_000
                )
                {
                    throw new ArgumentException(
                        $"Invalid coordinates for '{node.Id}'.",
                        nameof(inventory)
                    );
                }

                var seed = Convert.FromHexString(node.SigningSeedHex);
                AdvertSigningKey key;
                try
                {
                    key = AdvertSigningKey.ImportSeed(seed);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(seed);
                }

                generator.keys.Add(node.Id, key);
                if (!publicKeys.Add(Convert.ToHexString(key.PublicKey.AsSpan())))
                {
                    throw new ArgumentException(
                        "Each simulated node requires a distinct signing identity.",
                        nameof(inventory)
                    );
                }

                if (node.Observer is { } observer)
                {
                    if (
                        string.IsNullOrEmpty(observer.Region)
                        || observer.Region.Any(c => c is '/' or '+' or '#' or '\0')
                        || string.IsNullOrWhiteSpace(observer.Model)
                        || string.IsNullOrWhiteSpace(observer.FirmwareVersion)
                    )
                    {
                        throw new ArgumentException(
                            "Invalid observer configuration.",
                            nameof(inventory)
                        );
                    }
                    observers.Add(new(node.Id, key.PublicKey, node.Name, observer));
                }
            }

            foreach (var node in inventory.Nodes)
            {
                var endpoints = new HashSet<string>(StringComparer.Ordinal);
                foreach (var link in Links(node))
                {
                    if (
                        !generator.nodes.ContainsKey(link.NodeId)
                        || link.NodeId == node.Id
                        || link.DelayMilliseconds < 0
                        || link.JitterMilliseconds < 0
                        || link.JitterMilliseconds >= int.MaxValue - link.DelayMilliseconds
                        || !double.IsFinite(link.Loss)
                        || link.Loss is < 0 or > 1
                        || !double.IsFinite(link.FadePerRound)
                        || link.FadePerRound < 0
                        || link.InterferenceEvery < 0
                        || link.Rssi is < -127 or > 0
                        || link.Snr is double snr && !double.IsFinite(snr)
                        || !endpoints.Add(link.NodeId)
                    )
                    {
                        throw new ArgumentException(
                            $"Invalid or duplicate outgoing link from '{node.Id}' to '{link.NodeId}'.",
                            nameof(inventory)
                        );
                    }
                }
            }

            generator.Observers = observers.ToImmutable();
            return generator;
        }
        catch
        {
            generator.Dispose();
            throw;
        }
    }

    public ImmutableArray<ObserverHearing> Execute(
        string nodeId,
        Instant at,
        int prefixWidth = 1
    ) =>
        Transmit(
            nodeId,
            Advert(nodeId, at, prefixWidth),
            at,
            new Random(0),
            0,
            CancellationToken.None
        );

    public MeshCorePacket Advert(string nodeId, Instant at, int prefixWidth)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        LastTrace = [];
        if (!nodes.TryGetValue(nodeId, out var source))
        {
            throw new ArgumentException($"Unknown node ID '{nodeId}'.", nameof(nodeId));
        }

        if (prefixWidth is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixWidth));
        }

        if (
            at < Instant.FromUnixTimeSeconds(0)
            || at >= Instant.FromUnixTimeSeconds((long)uint.MaxValue + 1)
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(at),
                "ADVERT timestamp must fit an unsigned Unix-second value."
            );
        }

        return EncodeAppData(source)
            .Select(appData =>
                AdvertCodec.CreateSigned(keys[nodeId], (uint)at.ToUnixTimeSeconds(), appData)
            )
            .SelectMany(advert =>
                AdvertCodec
                    .Encode(advert)
                    .SelectLeft(error => new InvalidOperationException(
                        $"Invalid synthetic ADVERT: {error.Kind}."
                    ))
            )
            .Select(payload =>
                PacketCodec.Create(
                    RouteType.Flood,
                    PacketType.Advert,
                    payload,
                    pathWidth: prefixWidth
                )
            )
            .Match(left: error => throw error, right: packet => packet);
    }

    public ImmutableArray<ObserverHearing> Transmit(
        string nodeId,
        MeshCorePacket initial,
        Instant at,
        Random random,
        int round,
        CancellationToken cancellationToken
    ) => Transmit(nodeId, initial, at, random, round, null, cancellationToken);

    internal ImmutableArray<ObserverHearing> Transmit(
        string nodeId,
        MeshCorePacket initial,
        Instant at,
        Random random,
        int round,
        Func<string, bool>? inScope,
        CancellationToken cancellationToken
    )
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        LastTrace = [];
        if (!nodes[nodeId].Radio)
        {
            return [];
        }
        if (initial.PacketType != PacketType.Trace || initial.PathCount == 0)
        {
            OriginEvents++;
        }
        var prefixWidth = initial.PathWidth;
        var hearings = ImmutableArray.CreateBuilder<ObserverHearing>();
        var trace = ImmutableArray.CreateBuilder<NetworkTraceEntry>();
        var queue = new PriorityQueue<Arrival, (Instant Time, long Sequence)>();
        // A transmission tree carries one payload. Each repeater forwards at most once.
        var seen = new HashSet<string>(StringComparer.Ordinal) { nodeId };
        long sequence = 0,
            transmission = 0;
        Schedule(nodeId, initial, at);
        while (queue.TryDequeue(out var arrival, out var priority))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var receiver = nodes[arrival.ReceiverId];
            if (!receiver.Radio)
            {
                continue;
            }
            var raw = ImmutableArray.CreateRange(PacketCodec.Encode(arrival.Packet));
            int? hearingIndex = null;
            if (receiver.Observer is not null && receiver.Reporting)
            {
                hearingIndex = hearings.Count;
                hearings.Add(
                    new(
                        receiver.Id,
                        keys[receiver.Id].PublicKey,
                        raw,
                        priority.Time,
                        arrival.Rssi,
                        arrival.Snr,
                        receiver.PublishDelayMilliseconds
                    )
                );
            }

            string? drop = null;
            if (receiver.Role == NodeRole.Repeater && receiver.Forwarding && seen.Add(receiver.Id))
            {
                var packet = arrival.Packet;
                if (packet.PacketType == PacketType.Trace)
                {
                    drop = "trace requires a probe route";
                }
                else if (packet.RouteType is RouteType.Direct or RouteType.TransportDirect)
                {
                    if (
                        packet.PathCount > 0
                        && packet
                            .Path.AsSpan(..prefixWidth)
                            .SequenceEqual(keys[receiver.Id].PublicKey.AsSpan(..prefixWidth))
                    )
                    {
                        Schedule(
                            receiver.Id,
                            PacketCodec.Create(
                                packet.RouteType,
                                packet.PacketType,
                                packet.Payload.AsSpan(),
                                packet.Path.AsSpan(prefixWidth..),
                                prefixWidth,
                                packet.TransportCodes.AsSpan()
                            ),
                            priority.Time
                        );
                    }
                }
                else if (
                    packet.PathCount == 63
                    || packet.Path.Length + prefixWidth > PacketCodec.MaximumPathLength
                    || raw.Length + prefixWidth > PacketCodec.MaximumPacketLength
                )
                {
                    drop = "path/frame capacity";
                }
                else
                {
                    var path = packet.Path.AddRange(keys[receiver.Id].PublicKey.Take(prefixWidth));
                    Schedule(
                        receiver.Id,
                        PacketCodec.Create(
                            packet.RouteType,
                            packet.PacketType,
                            packet.Payload.AsSpan(),
                            path.AsSpan(),
                            prefixWidth,
                            packet.TransportCodes.AsSpan()
                        ),
                        priority.Time
                    );
                }
            }

            trace.Add(
                new(
                    arrival.TransmissionId,
                    arrival.TransmitterId,
                    receiver.Id,
                    raw,
                    priority.Time,
                    hearingIndex,
                    drop,
                    arrival.Snr
                )
            );
        }

        LastTrace = trace.ToImmutable();
        return hearings.ToImmutable();

        void Schedule(string transmitterId, MeshCorePacket packet, Instant time)
        {
            var id = transmission++;
            foreach (var link in Links(nodes[transmitterId]))
            {
                if (inScope is not null && !inScope(link.NodeId))
                {
                    continue;
                }
                if (link.Receive(random, round) is not { } signal)
                {
                    continue;
                }
                queue.Enqueue(
                    new(id, transmitterId, link.NodeId, packet, signal.Rssi, signal.Snr),
                    (time + Duration.FromMilliseconds(signal.Delay), sequence++)
                );
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var key in keys.Values)
        {
            key.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    private static ImmutableArray<NetworkNeighbour> Links(NetworkNode node) =>
        node.Neighbours.IsDefault ? [] : node.Neighbours;

    private static Either<InvalidOperationException, byte[]> EncodeAppData(NetworkNode node) =>
        AdvertAppDataCodec
            .Encode(
                new(
                    node.Role,
                    node.LatitudeMicrodegrees,
                    node.LongitudeMicrodegrees,
                    Name: node.Name
                )
            )
            .SelectLeft(error => new InvalidOperationException(
                $"Invalid synthetic ADVERT app data: {error.Kind}."
            ));

    private record Arrival(
        long TransmissionId,
        string TransmitterId,
        string ReceiverId,
        MeshCorePacket Packet,
        int? Rssi,
        double? Snr
    );
}
