using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class NetworkScenarioTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1760000000);

    [Theory]
    [InlineData("Busy")]
    [InlineData("Faults")]
    [InlineData("Lithuania")]
    public void Load_profiles_reject_unbounded_or_remote_runs(string scenario)
    {
        var options = new TrafficGeneratorOptions { Scenario = scenario };
        Assert.True(options.IsValid());
        Assert.False((options with { Endpoint = "ws://broker.example/mqtt" }).IsValid());
        Assert.False((options with { MaxReportsPerSecond = 101 }).IsValid());
        Assert.False((options with { DurationSeconds = 0 }).IsValid());
        Assert.False((options with { Rounds = 1001 }).IsValid());
        Assert.False((options with { IntervalMilliseconds = 0 }).IsValid());
    }

    [Fact]
    public void Busy_playback_has_quiet_minutes_and_bursts()
    {
        using var run = new NetworkScenario(
            new()
            {
                Scenario = "Busy",
                Rounds = 60,
                IntervalMilliseconds = 60000,
                StartAt = Start,
            }
        );
        var samples = run.Schedule(Start, CancellationToken.None).ToArray();
        var rates = Enumerable
            .Range(0, 60)
            .Select(minute => samples.Count(r => (int)r.Delay.TotalMinutes == minute))
            .Order()
            .ToArray();
        Assert.Equal(0, rates[0]);
        Assert.True(rates[^1] > rates[30]);
        Console.WriteLine(
            $"Busy: origins={run.OriginEvents}, reports={samples.Length}, median={(rates[29] + rates[30]) / 2d}, p95={rates[56]}, max={rates[^1]}"
        );
    }

    [Theory]
    [InlineData("Regional")]
    [InlineData("Partition")]
    [InlineData("LongLink")]
    public void Regional_overlap_tracks_the_bridge_and_weak_link(string name)
    {
        using var run = new NetworkScenario(new() { Scenario = name, StartAt = Start });
        var observers = run.Observers;
        Assert.Equal(2, observers.Count(o => o.Region == "SQQ"));
        Assert.Equal(observers[0].PublicKey[..2], observers[3].PublicKey[..2]);
        Assert.NotEqual(observers[0].PublicKey[..4], observers[3].PublicKey[..4]);
        var reports = run.Schedule(Start, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var packet));
                return (
                    Phase: (r.CompletedRounds!.Value - 1) / 4,
                    Payload: Convert.ToHexString(packet.Payload.AsSpan()),
                    Region: observers[r.ObserverIndex].Region,
                    Packet: packet,
                    Report: r
                );
            })
            .ToArray();
        var overlaps = new List<int>();
        for (var phase = 0; phase < 3; phase++)
        {
            var window = reports.Where(r => r.Phase == phase).ToArray();
            Assert.Contains(window, r => r.Region == "VNO");
            Assert.Contains(window, r => r.Region == "PLQ");
            overlaps.Add(
                window
                    .GroupBy(x => x.Payload)
                    .Count(group =>
                        group.Any(x => x.Region is "KUN" or "VNO")
                        && group.Any(x => x.Region is "PLQ" or "SQQ")
                    )
            );
        }
        Console.WriteLine($"{name} cross-cluster payloads: {string.Join('/', overlaps)}");
        Assert.Equal(overlaps[0], overlaps[2]);
        if (name == "Partition")
        {
            Assert.True(overlaps[0] > 0);
            Assert.Equal(0, overlaps[1]);
        }
        if (name == "Regional")
        {
            Assert.Equal([20, 20, 20], overlaps);
        }
        if (name == "LongLink")
        {
            Assert.Equal(0, overlaps[0]);
            Assert.True(overlaps[1] > 0);
            Assert.Contains(reports, r => r.Phase == 1 && r.Report.Rssi < -110);
            Assert.Contains(
                reports.Where(r => r.Phase == 1).GroupBy(r => (r.Payload, r.Report.ObserverIndex)),
                g => g.DistinctBy(x => x.Report.Raw).Count() > 1
            );
        }
    }

    [Theory]
    [InlineData("Peers")]
    [InlineData("Probes")]
    [InlineData("Sensors")]
    [InlineData("KaunasV2")]
    [InlineData("Lithuania")]
    [InlineData("Custom")]
    public void Seed_and_inventory_replay_hearings_independently_of_speed(string name)
    {
        var options = new TrafficGeneratorOptions
        {
            Scenario = name,
            Region = "KUN",
            Rounds = 32,
            StartAt = Start,
            Inventory =
                name == "Custom"
                    ? Path.Combine(AppContext.BaseDirectory, "example-network.json")
                    : null,
        };
        Assert.True(options.IsValid());
        using var first = new NetworkScenario(options);
        using var second = new NetworkScenario(options with { Speed = 40 });
        using var third = new NetworkScenario(options with { Seed = 43 });
        var samples = first.Schedule(Start, CancellationToken.None).ToArray();
        Assert.NotEmpty(samples);
        Assert.Equal(first.Observers.ToArray(), second.Observers.ToArray());
        Assert.Equal(samples, second.Schedule(Start, CancellationToken.None));
        Assert.NotEqual(samples, third.Schedule(Start, CancellationToken.None));
        Assert.Equal(samples.OrderBy(s => s.Delay), samples);
        if (name == "Custom")
        {
            Assert.Contains(samples, r => r.Status == "offline");
            Assert.Contains(samples, r => r.Status == "online");
            Assert.DoesNotContain(samples, r => r.ObserverIndex == 0 && r.CompletedRounds == 4);
        }
    }

    [Fact]
    public void Invalid_playback_and_inventory_are_rejected_before_publication()
    {
        var options = new TrafficGeneratorOptions
        {
            Scenario = "Custom",
            Region = "KUN",
            Inventory = Path.Combine(AppContext.BaseDirectory, "example-network.json"),
        };
        Assert.False((options with { Scenario = "missing" }).IsValid());
        Assert.False((options with { Speed = double.NaN }).IsValid());
        Assert.False((options with { Inventory = null }).IsValid());
        Assert.Throws<ArgumentException>(() => new NetworkScenario(options with { Rounds = 3 }));
        Assert.Throws<ArgumentException>(() =>
            new NetworkScenario(options with { StartAt = DateTimeOffset.MaxValue })
        );
        var config = NetworkInventory.Load(options.Inventory);
        Assert.Throws<ArgumentException>(() =>
            NetworkPacketGenerator.Load(config with { Nodes = [config.Nodes[0]] })
        );
    }

    [Fact]
    public void Kaunas_distribution_includes_short_long_and_scoped_floods()
    {
        using var scenario = new NetworkScenario(
            new()
            {
                Scenario = "KaunasV2",
                Region = "KUN",
                Rounds = 60,
                IntervalMilliseconds = 60000,
            }
        );
        using var fixture = new KaunasFixture();
        Assert.Equal(6, scenario.Observers.Length);
        Assert.Equal(
            fixture.CreateObservers(1, CancellationToken.None)[0].PublicKey,
            scenario.Observers[0].PublicKey
        );
        var reports = scenario
            .Schedule(Start, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var frame));
                return (
                    Report: r,
                    Frame: frame,
                    Group: Convert.ToHexString(frame.Payload.AsSpan())
                );
            })
            .ToArray();
        var groups = reports.GroupBy(x => x.Group).ToArray();
        var widths = reports
            .GroupBy(x => x.Frame.PathWidth)
            .OrderBy(g => g.Key)
            .Select(g => g.Count())
            .ToArray();
        Assert.Equal(3, widths.Length);
        Assert.True(widths[1] > widths[0] && widths[1] > widths[2]);
        Assert.Contains(reports, x => x.Frame.PathCount > 10);
        Assert.Contains(reports, x => x.Frame.PathCount == 0 && x.Report.ObserverIndex == 0);
        Assert.Contains(reports, x =>
            x.Frame.PacketType == PacketType.GroupText && x.Frame.RouteType == RouteType.Flood
        );
        Assert.Contains(reports, x =>
            x.Frame.PacketType == PacketType.GroupText
            && x.Frame.RouteType == RouteType.TransportFlood
        );
        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }
        Console.WriteLine(
            $"KUN: reports={reports.Length}, packets={reports.DistinctBy(x => x.Report.Raw).Count()}, payloads={groups.Length}, observers={Median(groups.Select(g => (double)g.DistinctBy(x => x.Report.ObserverIndex).Count()))}, hops={Median(reports.Select(x => (double)x.Frame.PathCount))}, widths={string.Join('/', widths)}, RSSI={Median(reports.Select(x => (double)x.Report.Rssi!.Value))}, SNR={Median(reports.Select(x => x.Report.Snr!.Value))}, reports/min={Median(reports.GroupBy(x => (int)x.Report.Delay.TotalMinutes).Select(g => (double)g.Count()))}, p95/min={reports.GroupBy(x => (int)x.Report.Delay.TotalMinutes).Select(g => g.Count()).Order().ElementAt(56)}, p95 hops={reports.Select(x => x.Frame.PathCount).Order().ElementAt((int)Math.Ceiling(.95 * reports.Length) - 1)}"
        );
    }

    [Fact]
    public async Task Outages_change_only_the_affected_capability_and_restart_has_a_fresh_queue()
    {
        var options = new TrafficGeneratorOptions
        {
            Scenario = "Outages",
            IntervalMilliseconds = 1000,
        };
        using var scenario = new NetworkScenario(options);
        Assert.False(scenario.InitiallyReporting(0));
        Assert.True(scenario.InitiallyReporting(1));
        var reports = scenario.Schedule(Start, CancellationToken.None).ToArray();
        int[] Reporters(int round) =>
            reports
                .Where(r => r.CompletedRounds == round + 1)
                .Select(r => r.ObserverIndex)
                .ToArray();
        Assert.Equal([1], Reporters(0));
        Assert.Equal([0, 1], Reporters(1));
        Assert.Equal([0], Reporters(2));
        Assert.Equal([1], Reporters(3));
        Assert.Equal([0, 1], Reporters(4));
        Assert.Empty(Reporters(5));
        Assert.Equal([0, 1], Reporters(6));
        Assert.Empty(Reporters(7));
        Assert.Equal([1, 0], Reporters(8));
        Assert.Equal([0, 1], Reporters(9));
        Assert.Equal([1], Reporters(10));
        Assert.Equal([0, 1], Reporters(11));
        var late = Assert.Single(reports, r => r.CompletedRounds == 9 && r.ObserverIndex == 0);
        Assert.Equal(TimeSpan.FromMilliseconds(1150), late.Delay - (late.Timestamp!.Value - Start));
        using var canceled = new CancellationTokenSource();
        await using var run = scenario
            .RunAsync(TimeProvider.System, canceled.Token)
            .GetAsyncEnumerator();
        Assert.True(await run.MoveNextAsync());
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.MoveNextAsync().AsTask());
        using var restarted = new NetworkScenario(options);
        Assert.Equal(scenario.Observers.ToArray(), restarted.Observers.ToArray());
        Assert.Equal(reports, restarted.Schedule(Start, CancellationToken.None));
    }

    [Fact]
    public void Directed_links_control_loss_signal_and_path_sharing()
    {
        var config = new ObserverConfiguration("synthetic", "KUN", "LT", "fixture", "2");
        using var net = NetworkPacketGenerator.Load(
            new NetworkInventory([
                new(
                    "source",
                    1.ToString("x64"),
                    "Source",
                    NodeRole.Client,
                    Neighbours:
                    [
                        new("relay", 5, -60, 12, JitterMilliseconds: 5),
                        new("second", 1, -108, -2, FadePerRound: 0.1, InterferenceEvery: 10),
                        new("lost", Loss: 1),
                    ]
                ),
                new(
                    "relay",
                    2.ToString("x64"),
                    "Relay",
                    NodeRole.Repeater,
                    Neighbours: [new("last", 1, null, null)],
                    Observer: config
                ),
                new("second", 3.ToString("x64"), "Second", NodeRole.Client, Observer: config),
                new(
                    "lost",
                    4.ToString("x64"),
                    "Lost",
                    NodeRole.Repeater,
                    Neighbours: [new("last")],
                    Observer: config
                ),
                new("last", 5.ToString("x64"), "Last", NodeRole.Client, Observer: config),
            ])
        );
        var rng = new Random(23);
        var at = Instant.FromDateTimeOffset(Start);
        var samples = new List<ObserverHearing>();
        for (var round = 0; round < 100; round++)
        {
            var width = 1 + round % 3;
            var packet = PacketCodec.Create(
                RouteType.TransportFlood,
                PacketType.GroupData,
                [1, 2],
                pathWidth: width,
                transportCodes: [1, 2, 3, 4]
            );
            var hearings = net.Transmit("source", packet, at, rng, round, CancellationToken.None);
            Assert.DoesNotContain(hearings, h => h.ObserverId == "lost");
            var last = Assert.Single(hearings, h => h.ObserverId == "last");
            Assert.Null(last.Rssi);
            Assert.Null(last.Snr);
            Assert.True(PacketCodec.TryDecode(last.Raw.AsSpan(), out var frame));
            Assert.Equal(1, frame.PathCount);
            Assert.Equal(width, frame.PathWidth);
            Assert.Equal(packet.TransportCodes.ToArray(), frame.TransportCodes.ToArray());
            Assert.Equal(packet.Payload.ToArray(), frame.Payload.ToArray());
            Assert.Equal(
                2,
                hearings.Select(h => Convert.ToHexString(h.Raw.AsSpan())).Distinct().Count()
            );
            if (round == 0)
            {
                Assert.Equal(3, hearings.Length);
            }
            samples.AddRange(hearings);
        }
        var strong = samples.Where(h => h.ObserverId == "relay").ToArray();
        var weak = samples.Where(h => h.ObserverId == "second").ToArray();
        Assert.Equal(100, strong.Length);
        Assert.InRange(weak.Length, 90, 99);
        Assert.InRange(strong.Average(h => h.Rssi!.Value), -62, -58);
        Assert.InRange(weak.Average(h => h.Rssi!.Value), -116, -110);
        Assert.True(weak.Take(10).Average(h => h.Snr) > weak.TakeLast(10).Average(h => h.Snr));
        Assert.True(strong.Select(h => h.HeardAt).Distinct().Count() > 1);
    }
}
