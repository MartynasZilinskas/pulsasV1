using NodaTime;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.TrafficGenerator.Simulation;

internal static class BusyNetwork
{
    public static NetworkInventory Expand(NetworkInventory peers)
    {
        var nodes = peers.Nodes.ToBuilder();
        for (var i = 0; i < 12; i++)
        {
            var id = $"monitor-{i}";
            var hub = 1 + i % 2;
            nodes.Add(
                new(
                    id,
                    NetworkScenario.Seed(id),
                    id,
                    NodeRole.Client,
                    Observer: nodes[hub].Observer
                )
            );
            nodes[hub] = nodes[hub] with
            {
                Neighbours = nodes[hub].Neighbours.Add(new(id, 80, -62 - i * 5, 12 - i, .12, 100)),
            };
        }
        return peers with { Nodes = nodes.ToImmutable() };
    }

    public static IEnumerable<ObserverHearing> Generate(
        NetworkPacketGenerator network,
        int round,
        Instant at,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var phase = round % 6;
        if (phase is 2 or 3)
        {
            yield break;
        }
        if (phase == 0)
        {
            foreach (var hearing in ProbeTraffic.Run(network, at, random, round, cancellationToken))
            {
                yield return hearing;
            }
        }
        if (phase == 4)
        {
            foreach (
                var hearing in PeerExchanges.Run(
                    network,
                    at,
                    random,
                    round / 6 % 7,
                    cancellationToken
                )
            )
            {
                yield return hearing;
            }
        }
        var messages = phase == 4 ? 3 : 1;
        for (var i = 0; i < messages; i++)
        {
            var time = at + Duration.FromMilliseconds(90 * i);
            var message = ConversationPackets.Message(round + i);
            var packet = ConversationPackets.Chat(
                i == 1 ? "#pulsas-lab" : "#test",
                message.Scope,
                i == 1 ? "Jonas" : "Rūta",
                message.Text,
                time.ToDateTimeOffset(),
                2
            );
            foreach (
                var hearing in network.Transmit(
                    i == 1 ? "listener" : "sender",
                    packet,
                    time,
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
}
