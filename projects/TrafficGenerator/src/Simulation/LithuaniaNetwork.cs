using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;

namespace Pulsas.TrafficGenerator.Simulation;

internal static class LithuaniaNetwork
{
    // Approximate town centres, not surveyed antenna locations. The region is
    // the receiving station's MQTT feed, not an administrative boundary.
    private record Site(
        string Name,
        int Lat,
        int Lon,
        string? Region = null,
        bool ReportingClient = false
    );

    private static readonly ImmutableArray<Site> Cities =
    [
        new("Vilnius", 54_687_000, 25_280_000, "VNO", true),
        new("Kaunas", 54_898_000, 23_904_000, "KUN", true),
        new("Klaipėda", 55_710_000, 21_131_000, "PLQ", true),
        new("Šiauliai", 55_934_000, 23_315_000, "SQQ", true),
        new("Panevėžys", 55_734_000, 24_358_000, "SQQ", true),
        new("Alytus", 54_396_000, 24_049_000, "KUN"),
        new("Marijampolė", 54_559_000, 23_350_000, "KUN"),
        new("Tauragė", 55_252_000, 22_290_000, "PLQ"),
        new("Telšiai", 55_981_000, 22_248_000, "PLQ"),
        new("Utena", 55_498_000, 25_601_000, "VNO"),
    ];

    private static readonly ImmutableArray<Site> Relays =
    [
        new("Elektrėnai", 54_786_000, 24_663_000),
        new("Širvintos", 55_043_000, 24_956_000),
        new("Ukmergė", 55_249_000, 24_763_000),
        new("Jonava", 55_073_000, 24_280_000),
        new("Kėdainiai", 55_288_000, 23_974_000),
        new("Baisogala", 55_639_000, 23_721_000),
        new("Radviliškis", 55_811_000, 23_548_000),
        new("Kelmė", 55_631_000, 22_934_000),
        new("Raseiniai", 55_379_000, 23_123_000),
        new("Ariogala", 55_262_000, 23_477_000),
        new("Kryžkalnis", 55_464_000, 22_697_000),
        new("Rietavas", 55_723_000, 21_933_000),
        new("Gargždai", 55_710_000, 21_395_000),
        new("Šilutė", 55_344_000, 21_473_000),
        new("Prienai", 54_636_000, 23_945_000),
        new("Molėtai", 55_232_000, 25_417_000),
        new("Anykščiai", 55_525_000, 25_103_000),
        new("Kupiškis", 55_841_000, 24_977_000),
        new("Plungė", 55_911_000, 21_844_000),
        new("Kuršėnai", 55_985_000, 22_936_000),
    ];

    private static readonly DateTimeZone LocalTime = DateTimeZoneProviders.Tzdb["Europe/Vilnius"];
    private const string Rover = "LT Mobile";

    public static NetworkInventory Create(TrafficGeneratorOptions options)
    {
        var sites = Cities.AddRange(Relays);
        var links = sites.ToDictionary(site => site.Name, _ => new List<NetworkNeighbour>());
        void Corridor(double loss, params string[] stops)
        {
            foreach (var (a, b) in stops.Zip(stops.Skip(1)))
            {
                links[a].Add(new(b, 310, -91, 7, loss, 100));
                links[b].Add(new(a, 365, -98, 4, loss * 1.5, 120));
            }
        }

        Corridor(0, "Vilnius", "Elektrėnai", "Kaunas", "Jonava", "Ukmergė", "Širvintos", "Vilnius");
        Corridor(
            .04,
            "Kaunas",
            "Kėdainiai",
            "Baisogala",
            "Radviliškis",
            "Šiauliai",
            "Kuršėnai",
            "Telšiai",
            "Plungė",
            "Gargždai",
            "Klaipėda"
        );
        Corridor(.06, "Kaunas", "Ariogala", "Raseiniai", "Kryžkalnis", "Rietavas", "Gargždai");
        Corridor(.09, "Kryžkalnis", "Kelmė", "Šiauliai");
        Corridor(.12, "Kryžkalnis", "Tauragė", "Šilutė", "Klaipėda");
        Corridor(.05, "Kaunas", "Prienai", "Alytus");
        Corridor(.09, "Prienai", "Marijampolė");
        Corridor(
            .08,
            "Vilnius",
            "Molėtai",
            "Utena",
            "Anykščiai",
            "Kupiškis",
            "Panevėžys",
            "Radviliškis"
        );
        Corridor(.05, "Ukmergė", "Anykščiai");

        var nodes = ImmutableArray.CreateBuilder<NetworkNode>();
        var station = 0;
        foreach (var site in sites)
        {
            var city = site.Name;
            ObserverConfiguration? observer = site.Region is null
                ? null
                : ObserverConfiguration.Sample(options.Endpoint, site.Region, station++);
            if (site.Region is { } region)
            {
                var room = city + " Room";
                var client = city + " Field";
                links[city].Add(new(room, 75, -64, 12, JitterMilliseconds: 20));
                links[city].Add(new(client, 110, -79, 8, .03));
                nodes.Add(
                    new(
                        room,
                        Seed(room),
                        room,
                        NodeRole.RoomServer,
                        site.Lat + 7100,
                        site.Lon - 9800,
                        [new(city, 60, -68, 11)],
                        ObserverConfiguration.Sample(options.Endpoint, region, station++)
                    )
                );
                nodes.Add(
                    new(
                        client,
                        Seed(client),
                        client,
                        NodeRole.Client,
                        site.Lat - 5200,
                        site.Lon + 11700,
                        [new(city, 90, -82, 8, JitterMilliseconds: 40), new(room, 70, -75, 9)],
                        site.ReportingClient
                            ? ObserverConfiguration.Sample(options.Endpoint, region, station++)
                            : null
                    )
                );
            }
            nodes.Add(
                new(
                    city,
                    Seed(city),
                    city,
                    NodeRole.Repeater,
                    site.Lat,
                    site.Lon,
                    [.. links[city]],
                    observer
                )
            );
        }
        nodes.Add(new(Rover, Seed(Rover), Rover, NodeRole.Client));
        return new(nodes.ToImmutable());

        static string Seed(string name) => NetworkScenario.Seed($"lt/{name}");
    }

    public static IEnumerable<ObserverHearing> Run(
        NetworkPacketGenerator network,
        LithuaniaChat chat,
        int round,
        Instant at,
        Random random,
        CancellationToken cancellationToken
    )
    {
        var phase = round % 12;
        // Lose the short Vilnius–Kaunas corridor. The northern route stays up.
        network.SetState("Elektrėnai", radio: phase is < 4 or >= 8);
        var coast = network.Node("Klaipėda");
        var links = coast.Neighbours.Where(link => link.NodeId != "Telšiai").ToImmutableArray();
        if (phase is 8 or 9)
        {
            links = links.Add(new("Telšiai", 220, -116, -10, .35, 40));
        }
        network.UpdateStation(coast with { Neighbours = links });

        var width = phase switch
        {
            2 or 5 or 8 => 1,
            7 => 3,
            _ => 2,
        };
        var offset = 0;
        var hearings = ImmutableArray.CreateBuilder<ObserverHearing>();
        void Send(string from, MeshCorePacket packet, Func<string, bool>? inScope = null)
        {
            hearings.AddRange(
                network.Transmit(
                    from,
                    packet,
                    at + Duration.FromMilliseconds(offset),
                    random,
                    round,
                    inScope,
                    cancellationToken
                )
            );
            offset += 150;
        }
        // Each cycle introduces the fixed stations. A local advert is a zero-hop
        // DIRECT, not a flood filtered after the fact.
        foreach (var site in Relays.Skip(phase * 2).Take(2))
        {
            Send(site.Name, network.Advert(site.Name, at, width));
        }
        if (phase < Cities.Length)
        {
            var city = Cities[phase].Name;
            Send(city, network.Advert(city, at, width));
            foreach (var id in new[] { city + " Room", city + " Field" })
            {
                var advert = network.Advert(id, at, width);
                Send(
                    id,
                    PacketCodec.Create(
                        RouteType.Direct,
                        PacketType.Advert,
                        advert.Payload.AsSpan(),
                        pathWidth: width
                    )
                );
            }
        }
        foreach (var message in chat.ForRound(phase))
        {
            Send(
                message.City + " Field",
                ConversationPackets.Chat(
                    message.Channel,
                    message.Scope,
                    message.City,
                    message.Text,
                    at.ToDateTimeOffset(),
                    width
                ),
                message.InScope
            );
        }

        var local = at.InZone(LocalTime);
        var messages = local.Hour switch
        {
            < 6 => 0,
            >= 17 and < 22 => 3,
            _ => 1,
        };
        for (var i = 0; i < messages; i++)
        {
            // The five larger cities generate twice as many local checks on average.
            var city = Cities[random.Next(Cities.Length + 5) % Cities.Length].Name;
            var sender = city + " Field";
            var room = city + " Room";
            var body = PeerPackets.Text(
                (uint)at.ToUnixTimeSeconds(),
                0,
                $"{city}: ryšio patikra {round}/{i}"
            );
            Send(
                sender,
                PeerPackets.Datagram(
                    PacketType.Text,
                    RouteType.Direct,
                    network.Identity(room).PublicKey[0],
                    network.Identity(sender).PublicKey[0],
                    PeerPackets
                        .Seal(PeerPackets.SharedSecret(sender, room).AsSpan(), body.AsSpan())
                        .AsSpan()
                )
            );
        }
        if (phase % 3 == 0)
        {
            // An out-and-back trip, driven by simulated local time rather than playback speed.
            var minutes = local.Hour % 4 * 60 + local.Minute;
            var fraction = Math.Min(minutes, 240 - minutes) / 120d;
            var nearest =
                fraction < .25 ? "Vilnius"
                : fraction < .75 ? "Elektrėnai"
                : "Kaunas";
            var mobile = network.Node(Rover) with
            {
                LatitudeMicrodegrees = 54_687_000 + (int)(211_000 * fraction),
                LongitudeMicrodegrees = 25_280_000 - (int)(1_376_000 * fraction),
                Neighbours = [new(nearest, 100, -78, 9, .06, 50)],
            };
            network.UpdateStation(mobile);
            Send(Rover, network.Advert(Rover, at, width));
        }
        return hearings.ToImmutable();
    }
}
