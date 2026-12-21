using System.Collections.Immutable;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.TrafficGenerator.Simulation;

internal static class KaunasNetwork
{
    // The positions of the additional nodes and their links are synthetic, not a radio survey.
    public static NetworkInventory Create(TrafficGeneratorOptions options)
    {
        var observer = new ObserverConfiguration(
            options.Endpoint,
            options.Region,
            "LT",
            "synthetic",
            "pulsas-generator-2"
        );
        var nodes = ImmutableArray.CreateBuilder<NetworkNode>();
        const int count = 14;
        var pinned = KaunasFixture.Repeaters;
        string Id(int i) => i < pinned.Length ? pinned[i].Id : $"hill-{i}";
        int[] receivers = [2, 5, 8, 11, 13];
        for (var i = 0; i < count; i++)
        {
            var id = Id(i);
            var claims = i < pinned.Length ? pinned[i].Claims : null;
            var seed = claims is null
                ? NetworkScenario.Seed(id)
                : Convert.ToHexStringLower(KaunasFixture.Seed(id));
            var neighbours = ImmutableArray.CreateBuilder<NetworkNeighbour>();
            if (i > 0)
            {
                neighbours.Add(new(Id(i - 1), 420, -96, 5, JitterMilliseconds: 120));
            }
            if (i < count - 1)
            {
                neighbours.Add(new(Id(i + 1), 360, -79, 10, JitterMilliseconds: 200));
            }
            var index = Array.IndexOf(receivers, i);
            if (index >= 0)
            {
                neighbours.Add(
                    new(
                        $"station-{index}",
                        80,
                        -55 - index * 14,
                        12 - index * 4,
                        Loss: .12,
                        JitterMilliseconds: 80
                    )
                );
            }
            nodes.Add(
                new(
                    id,
                    seed,
                    claims?.Name ?? id,
                    NodeRole.Repeater,
                    claims?.LatitudeMicrodegrees ?? 54_925_000 + i * 800,
                    claims?.LongitudeMicrodegrees ?? 23_880_000 + i * 1700,
                    neighbours.ToImmutable(),
                    i == 0 ? observer : null
                )
            );
        }
        for (var i = 0; i < receivers.Length; i++)
        {
            var id = $"station-{i}";
            nodes.Add(
                new(
                    id,
                    NetworkScenario.Seed(id),
                    id,
                    i == 4 ? NodeRole.Client : NodeRole.RoomServer,
                    Neighbours: [new(Id(receivers[i]), 150)],
                    Observer: observer
                )
            );
        }
        for (var i = 0; i < 10; i++)
        {
            var id = $"client-{i}";
            nodes.Add(
                new(
                    id,
                    NetworkScenario.Seed(id),
                    id,
                    NodeRole.Client,
                    Neighbours: [new(Id(i), 100, -102, 3, JitterMilliseconds: 100)]
                )
            );
        }
        return new(nodes.ToImmutable());
    }
}
