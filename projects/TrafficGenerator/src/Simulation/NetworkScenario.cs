using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;

namespace Pulsas.TrafficGenerator.Simulation;

public class NetworkScenario : IDisposable
{
    private readonly NetworkPacketGenerator network;
    private readonly NetworkInventory inventory;
    private readonly TrafficGeneratorOptions options;
    private readonly LithuaniaChat? chat;

    public NetworkScenario(TrafficGeneratorOptions options)
    {
        if (!options.IsValid() || options.Scenario == "Kaunas")
        {
            throw new ArgumentException("Expected a valid network scenario.", nameof(options));
        }
        this.options = options;
        chat = options.Scenario == "Lithuania" ? new LithuaniaChat(options.Seed) : null;
        inventory = options.Scenario switch
        {
            "Custom" => NetworkInventory.Load(options.Inventory!),
            "Conversations" or "Peers" or "Probes" or "Sensors" or "Faults" => Peers(options),
            "Busy" => BusyNetwork.Expand(Peers(options)),
            "KaunasV2" => KaunasNetwork.Create(options),
            "Lithuania" => LithuaniaNetwork.Create(options),
            "Regional" or "Partition" or "LongLink" => RegionalNetwork.Create(options),
            _ => Repeater(options),
        };
        var first = options.StartAt ?? DateTimeOffset.UtcNow;
        if (
            inventory.Nodes.IsDefaultOrEmpty
            || !inventory.Nodes.Any(n => n.Observer != null)
            || options.SimulatedStatus
                && inventory.Nodes.Count(n => n.Observer != null)
                    > SimulatedStatusSnapshot.MaximumObservers
            || options.Scenario == "Custom"
                && inventory.Nodes.Any(n =>
                    n.Observer != null && n.Observer.Region != options.Region
                )
            || inventory.PrefixWidth is < 1 or > 3
            || inventory.AdvertWeight < 0
            || inventory.ChatWeight < 0
            || (long)inventory.AdvertWeight + inventory.ChatWeight is < 1 or > int.MaxValue
            || first.ToUnixTimeSeconds() < 0
            || first.ToUnixTimeSeconds()
                + (long)options.Rounds * options.IntervalMilliseconds / 1000
                >= uint.MaxValue
            || options.Scenario == "Conversations"
                && first.ToUnixTimeSeconds() + 4L * options.IntervalMilliseconds / 1000 < 1
            || !inventory.Changes.IsDefault
                && inventory.Changes.Any(c =>
                    c.Round < 0
                    || c.Round >= options.Rounds
                    || c.PublishDelayMilliseconds < 0
                    || !inventory.Nodes.Any(n => n.Id == c.Node)
                )
        )
        {
            throw new ArgumentException(
                "Invalid scenario schedule, node reference or traffic weights.",
                nameof(options)
            );
        }
        network = NetworkPacketGenerator.Load(inventory);
    }

    // Reset mutable radio and forwarding state without re-reading a custom inventory mid-run.
    private NetworkScenario(NetworkScenario previous)
    {
        options = previous.options;
        chat = previous.chat;
        inventory = previous.inventory;
        network = NetworkPacketGenerator.Load(inventory);
    }

    internal NetworkScenario NextCycle() => new(this);

    public ImmutableArray<ObserverIdentity> Observers =>
        [
            .. network.Observers.Select(o => new ObserverIdentity(
                Convert.ToHexStringLower(o.PublicKey.AsSpan()),
                o.Name,
                o.Configuration.Region,
                o.Configuration.Model,
                o.Configuration.FirmwareVersion,
                o.Configuration.ClientVersion
            )),
        ];

    public bool InitiallyReporting(int index) =>
        network.Node(network.Observers[index].Id).Reporting;

    public long OriginEvents => network.OriginEvents;

    internal static string Seed(string id) =>
        Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"Pulsas.TrafficGenerator/network/v1/{id}"))
        );

    private static NetworkInventory Repeater(TrafficGeneratorOptions config)
    {
        return new([
            new(
                "relay",
                Seed("relay"),
                "Relay",
                NodeRole.Repeater,
                Neighbours: [new("listener", 50)],
                Observer: ObserverConfiguration.Sample(config.Endpoint, config.Region, 0),
                Reporting: config.Scenario != "Outages"
            ),
            new(
                "sender",
                Seed("sender"),
                "Sender",
                NodeRole.Repeater,
                Neighbours: [new("relay", 25)]
            ),
            new(
                "listener",
                Seed("listener"),
                "Listener",
                NodeRole.Client,
                Observer: ObserverConfiguration.Sample(config.Endpoint, config.Region, 1)
            ),
        ]);
    }

    private static NetworkInventory Peers(TrafficGeneratorOptions config)
    {
        var station = 0;
        NetworkNode Peer(string id, NodeRole role, string first, string second) =>
            new(
                id,
                Seed(id),
                id,
                role,
                Neighbours: [new(first, 50), new(second, 130)],
                Observer: ObserverConfiguration.Sample(config.Endpoint, config.Region, station++)
            );
        return new([
            Peer("sender", NodeRole.Client, "relay", "backup"),
            Peer("relay", NodeRole.Repeater, "sender", "listener"),
            Peer("backup", NodeRole.Repeater, "sender", "listener"),
            Peer("listener", NodeRole.Client, "relay", "backup"),
        ]);
    }

    public async IAsyncEnumerable<KaunasFixture.ScheduledReport> RunAsync(
        TimeProvider time,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var clock = time.GetTimestamp();
        var online = network.Observers.Select(o => network.Node(o.Id).Reporting).ToArray();
        var sendHeartbeats = options.SimulatedStatus || options.LocalBroker;
        var heartbeat = TimeSpan.FromSeconds(15);
        foreach (var report in Schedule(options.StartAt ?? time.GetUtcNow(), cancellationToken))
        {
            var due = report.Delay / options.Speed;
            // Throttled publication can lag far behind the simulated schedule.
            while (sendHeartbeats && (heartbeat < due || heartbeat <= time.GetElapsedTime(clock)))
            {
                var until = heartbeat - time.GetElapsedTime(clock);
                if (until > TimeSpan.Zero)
                {
                    await Task.Delay(until, time, cancellationToken);
                }
                for (var i = 0; i < online.Length; i++)
                {
                    if (online[i])
                    {
                        yield return new(heartbeat, "", i, Status: "online");
                    }
                }
                heartbeat = time.GetElapsedTime(clock) + TimeSpan.FromSeconds(15);
            }
            var wait = due - time.GetElapsedTime(clock);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (report.Status is string state)
            {
                online[report.ObserverIndex] = state == "online";
            }
            yield return report;
        }
    }

    public IEnumerable<KaunasFixture.ScheduledReport> Schedule(
        DateTimeOffset start,
        CancellationToken cancellationToken
    )
    {
        var indices = network
            .Observers.Select((o, i) => (o.Id, i))
            .ToDictionary(x => x.Id, x => x.i);
        var random = new Random(options.Seed);
        var queue = new PriorityQueue<KaunasFixture.ScheduledReport, (TimeSpan Due, long Order)>();
        long sequence = 0;
        void Enqueue(KaunasFixture.ScheduledReport report) =>
            queue.Enqueue(report, (report.Delay, sequence++));
        for (var round = 0; round < options.Rounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = TimeSpan.FromMilliseconds((long)round * options.IntervalMilliseconds);
            var at = Instant.FromDateTimeOffset(start + elapsed);
            if (options.Scenario == "Outages")
            {
                var previous = network.Node("relay").Reporting;
                network.SetState(
                    "relay",
                    radio: round is not (5 or 7),
                    forwarding: round != 2,
                    reporting: round is not (0 or 3 or 7 or 10),
                    publishDelayMilliseconds: round == 8 ? options.IntervalMilliseconds + 150 : 0
                );
                var current = network.Node("relay").Reporting;
                if (previous != current)
                {
                    Enqueue(
                        new(elapsed, "", indices["relay"], Status: current ? "online" : "offline")
                    );
                }
            }
            if (!inventory.Changes.IsDefault)
            {
                foreach (var change in inventory.Changes.Where(c => c.Round == round))
                {
                    var previous = network.Node(change.Node).Reporting;
                    network.SetState(
                        change.Node,
                        change.Radio,
                        change.Forwarding,
                        change.Reporting,
                        change.PublishDelayMilliseconds
                    );
                    if (
                        change.Reporting is bool current
                        && current != previous
                        && indices.TryGetValue(change.Node, out var index)
                    )
                    {
                        Enqueue(new(elapsed, "", index, Status: current ? "online" : "offline"));
                    }
                }
            }
            foreach (var hearing in Generate(round, at, random, cancellationToken))
            {
                var heard = hearing.HeardAt.ToDateTimeOffset();
                var due =
                    heard - start + TimeSpan.FromMilliseconds(hearing.PublishDelayMilliseconds);
                var report = new KaunasFixture.ScheduledReport(
                    due,
                    Convert.ToHexStringLower(hearing.Raw.AsSpan()),
                    indices[hearing.ObserverId],
                    round + 1,
                    heard,
                    hearing.Rssi,
                    hearing.Snr
                );
                Enqueue(report);
                if (options.Scenario == "Faults" && round % 12 == 8)
                {
                    Enqueue(report);
                }
            }
            var until = elapsed + TimeSpan.FromMilliseconds(options.IntervalMilliseconds);
            while (queue.TryPeek(out var next, out _) && next.Delay < until)
            {
                yield return queue.Dequeue();
            }
        }
        while (queue.TryDequeue(out var pending, out _))
        {
            yield return pending;
        }
    }

    private IEnumerable<ObserverHearing> Generate(
        int round,
        Instant at,
        Random random,
        CancellationToken cancellationToken
    )
    {
        if (options.Scenario == "Conversations")
        {
            return Conversations(round, at, random, cancellationToken);
        }
        if (options.Scenario == "Busy")
        {
            return BusyNetwork.Generate(network, round, at, random, cancellationToken);
        }
        if (options.Scenario == "Faults")
        {
            return FaultTraffic.Generate(
                network,
                round,
                at,
                random,
                options.IntervalMilliseconds,
                cancellationToken
            );
        }
        if (options.Scenario == "Peers")
        {
            return PeerExchanges.Run(network, at, random, round, cancellationToken);
        }
        if (options.Scenario == "Probes")
        {
            return ProbeTraffic.Run(network, at, random, round, cancellationToken);
        }
        if (options.Scenario == "Lithuania")
        {
            return LithuaniaNetwork.Run(network, chat!, round, at, random, cancellationToken);
        }
        if (options.Scenario is "Regional" or "Partition" or "LongLink")
        {
            return RegionalNetwork.Run(
                network,
                options.Scenario,
                round,
                at,
                random,
                cancellationToken
            );
        }
        if (options.Scenario == "Sensors")
        {
            var sample = SensorTraffic.Packet(round, at.ToDateTimeOffset(), inventory.PrefixWidth);
            return sample is null
                ? []
                : network.Transmit("sender", sample, at, random, round, cancellationToken);
        }
        if (options.Scenario == "KaunasV2")
        {
            var origin = inventory.Nodes[round % inventory.Nodes.Length];
            var width = (round % 10) switch
            {
                2 or 6 or 8 => 1,
                9 => 3,
                _ => 2,
            };
            var advert = network.Advert(origin.Id, at, width);
            var chat = Chat(round, at, width);
            return network
                .Transmit(origin.Id, advert, at, random, round, cancellationToken)
                .Concat(
                    network.Transmit(
                        $"client-{round % 10}",
                        chat,
                        at + Duration.FromMilliseconds(700),
                        random,
                        round,
                        cancellationToken
                    )
                );
        }
        var custom = options.Scenario == "Custom";
        var source =
            custom ? inventory.Nodes[round % inventory.Nodes.Length].Id
            : round == 0 ? "relay"
            : "sender";
        var packet =
            custom
            && random.Next(inventory.AdvertWeight + inventory.ChatWeight) >= inventory.AdvertWeight
                ? Chat(round, at, inventory.PrefixWidth)
                : network.Advert(source, at, inventory.PrefixWidth);
        return network.Transmit(source, packet, at, random, round, cancellationToken);
    }

    private static MeshCorePacket Chat(int index, Instant at, int width)
    {
        var message = ConversationPackets.Message(index);
        return ConversationPackets.Chat(
            message.Channel,
            message.Scope,
            index % 2 == 0 ? "Rūta" : "Jonas",
            message.Text,
            at.ToDateTimeOffset(),
            width
        );
    }

    private IEnumerable<ObserverHearing> Conversations(
        int round,
        Instant at,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var slot = round % 12;
        var source = slot switch
        {
            0 => "relay",
            1 => "listener",
            2 => "backup",
            _ => "sender",
        };
        var role = slot switch
        {
            1 => NodeRole.RoomServer,
            3 => NodeRole.Sensor,
            _ => network.Node(source).Role,
        };
        var timestamp =
            slot == 6
                ? at - Duration.FromMilliseconds(2L * options.IntervalMilliseconds + 1000)
                : at;
        var packet = ConversationPackets.Advert(
            network.Identity(source),
            new(
                role,
                slot == 3 ? null : 54_900_000 + slot * 100,
                slot == 3 ? null : 23_900_000,
                Name: slot == 3 ? null
                    : slot == 5 ? "Renamed"
                    : source
            ),
            timestamp.ToDateTimeOffset(),
            2,
            slot == 2 ? RouteType.Direct : RouteType.Flood
        );
        if (slot == 1)
        {
            packet = PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.Advert,
                packet.Payload.AsSpan(),
                pathWidth: 2,
                transportCodes: ConversationPackets.ScopeTransportCodes(
                    "#lt",
                    packet.Payload.AsSpan(),
                    PacketType.Advert
                )
            );
        }
        foreach (
            var hearing in network.Transmit(source, packet, at, random, round, cancellationToken)
        )
        {
            yield return hearing;
        }
        if (slot == 0)
        {
            yield break;
        }
        var chatSource = slot % 2 == 0 ? "listener" : "sender";
        foreach (
            var hearing in network.Transmit(
                chatSource,
                Chat(slot - 1, at, 2),
                at + Duration.FromMilliseconds(300),
                random,
                round,
                cancellationToken
            )
        )
        {
            yield return hearing;
        }
        if (slot == 7)
        {
            foreach (
                var hearing in network.Transmit(
                    "listener",
                    Chat(1, at, 2),
                    at + Duration.FromMilliseconds(350),
                    random,
                    round,
                    cancellationToken
                )
            )
            {
                yield return hearing;
            }
        }
    }

    public void Dispose() => network.Dispose();
}
