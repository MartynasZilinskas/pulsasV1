using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.TrafficGenerator.Simulation;

internal static class RegionalNetwork
{
    public static readonly ImmutableArray<string> Regions = ["KUN", "VNO", "PLQ", "SQQ"];

    public static NetworkInventory Create(TrafficGeneratorOptions options)
    {
        var station = 0;
        NetworkNode Station(
            string id,
            string region,
            ImmutableArray<NetworkNeighbour> links,
            int? seed = null
        ) =>
            new(
                id,
                seed?.ToString("x64") ?? NetworkScenario.Seed(id),
                id,
                NodeRole.Repeater,
                Neighbours: links,
                Observer: ObserverConfiguration.Sample(options.Endpoint, region, station++)
            );
        // The two public fixture seeds from collision.json share one byte, not two.
        return new([
            Station("west", "KUN", [new("city", 120), new("bridge", 160)], 4),
            Station("city", "VNO", [new("west", 100)]),
            Station("coast", "PLQ", [new("east", 110)]),
            Station("east", "SQQ", [new("coast", 150), new("north", 90), new("bridge", 165)], 5),
            Station("north", "SQQ", [new("east", 95)]),
            new(
                "bridge",
                NetworkScenario.Seed("bridge"),
                "Bridge",
                NodeRole.Repeater,
                Neighbours: [new("west", 160), new("east", 160)]
            ),
            new(
                "rover",
                NetworkScenario.Seed("rover"),
                "Rover",
                NodeRole.Client,
                54_920_000,
                23_900_000,
                [new("west", 80)]
            ),
        ]);
    }

    public static IEnumerable<ObserverHearing> Run(
        NetworkPacketGenerator network,
        string scenario,
        int round,
        Instant at,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var phase = round % 12;
        var during = phase is >= 4 and < 8;
        network.SetState(
            "bridge",
            radio: scenario == "Regional" || (scenario == "Partition" && !during)
        );
        var east = network.Node("east");
        var links = east
            .Neighbours.Where(l => l.NodeId is not ("city" or "west"))
            .ToImmutableArray();
        if (scenario == "LongLink" && during)
        {
            links = links
                .Add(new("city", 280, -116, -9, Loss: .15, JitterMilliseconds: 50))
                .Add(new("west", 420, -118, -11, Loss: .3));
        }
        network.UpdateStation(east with { Neighbours = links });
        var rover = network.Node("rover");
        network.UpdateStation(
            rover with
            {
                LongitudeMicrodegrees = 23_900_000 + phase * 5000,
                Neighbours =
                [
                    new(phase < 6 ? "west" : "east", 80, -65 - (phase % 6) * 8, 12 - phase % 6 * 2),
                ],
            }
        );
        var width = phase % 2 + 1;
        var offset = 0;
        foreach (var id in new[] { "west", "east", "rover", "city", "coast" })
        {
            var start = at + Duration.FromMilliseconds(offset);
            foreach (
                var hearing in network.Transmit(
                    id,
                    network.Advert(id, start, width),
                    start,
                    random,
                    round,
                    cancellationToken
                )
            )
            {
                yield return hearing;
            }
            offset += 180;
        }
    }
}
