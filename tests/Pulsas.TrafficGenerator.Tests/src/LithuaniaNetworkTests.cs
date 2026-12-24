using System.Text.Json;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class LithuaniaNetworkTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Seed_shuffles_the_channel_rotation_and_each_cycle_draws_new_messages()
    {
        static string[][] Rotation(int seed)
        {
            using var run = new NetworkScenario(new() { Seed = seed, Rounds = 24 });
            return run.Schedule(Noon, CancellationToken.None)
                .Select(report =>
                {
                    Assert.True(
                        PacketCodec.TryDecode(Convert.FromHexString(report.Raw), out var frame)
                    );
                    return (Round: report.CompletedRounds!.Value - 1, Frame: frame);
                })
                .Where(r => r.Frame.PacketType == PacketType.GroupText)
                .GroupBy(r => r.Round / 12)
                .Select(cycle =>
                    cycle.Select(r => r.Frame.Payload[0].ToString("X2")).Distinct().ToArray()
                )
                .ToArray();
        }

        var cycles = Rotation(42);
        Assert.Equal(2, cycles.Length);
        Assert.All(cycles, channels => Assert.Equal(25, channels.Length));
        Assert.Equal(cycles[0], Rotation(42)[0]);
        Assert.NotEqual(cycles[0], Rotation(97)[0]);
        Assert.NotEqual(cycles[0], cycles[1]);
    }

    [Fact]
    public void County_and_regional_chats_are_heard_only_within_their_forwarding_area()
    {
        using var run = new NetworkScenario(new() { Rounds = 36 });
        var observers = run.Observers;
        var reports = run.Schedule(Noon, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var frame));
                return (Frame: frame, Observer: observers[r.ObserverIndex]);
            })
            .Where(r => r.Frame.PacketType == PacketType.GroupText)
            .ToLookup(r => r.Frame.Payload[0], r => r.Observer);

        foreach (
            var (channel, city) in new[]
            {
                ("#vilnius", "Vilnius"),
                ("#kaunas", "Kaunas"),
                ("#klaipeda", "Klaipėda"),
                ("#siauliai", "Šiauliai"),
                ("#panevezys", "Panevėžys"),
                ("#utena", "Utena"),
                ("#alytus", "Alytus"),
                ("#marijampole", "Marijampolė"),
                ("#taurage", "Tauragė"),
                ("#telsiai", "Telšiai"),
            }
        )
        {
            using var key = GroupChannelKey.FromHashtag(channel);
            var receivers = reports[key.ChannelHash];
            Assert.Contains(receivers, observer => observer.Name == city);
            Assert.All(receivers, observer =>
                Assert.StartsWith(city, observer.Name, StringComparison.Ordinal)
            );
        }
        foreach (
            var (channel, region) in new[]
            {
                ("#rytu-lietuva", "VNO"),
                ("#pietu-lietuva", "KUN"),
                ("#vakaru-lietuva", "PLQ"),
                ("#siaures-lietuva", "SQQ"),
                ("#testing", "KUN"),
            }
        )
        {
            using var key = GroupChannelKey.FromHashtag(channel);
            var receivers = reports[key.ChannelHash];
            Assert.Equal(region, Assert.Single(receivers.Select(o => o.Region).Distinct()));
            Assert.True(
                receivers.Select(o => o.Name.Split(' ')[0]).Distinct().Count() >= 2,
                channel
            );
        }
    }

    [Fact]
    public void Stations_report_distinct_board_firmware_and_client_profiles()
    {
        using var run = new NetworkScenario(new() { Scenario = "Lithuania" });
        var observers = run.Observers;
        Assert.True(observers.DistinctBy(o => o.Model).Count() > 1);
        Assert.True(observers.DistinctBy(o => o.Firmware).Count() > 1);
        Assert.True(observers.DistinctBy(o => o.ClientVersion).Count() > 1);
        foreach (var observer in observers)
        {
            using var report = JsonDocument.Parse(ObserverReports.Status(observer, "online", Noon));
            var status = report.RootElement;
            Assert.Equal(observer.Model, status.GetProperty("model").GetString());
            Assert.Equal(observer.Firmware, status.GetProperty("firmware_version").GetString());
            Assert.False(string.IsNullOrWhiteSpace(observer.ClientVersion));
            Assert.Equal(observer.ClientVersion, status.GetProperty("client_version").GetString());
        }
    }

    [Fact]
    public void A_day_of_traffic_reaches_every_site_and_mixes_local_and_countrywide_floods()
    {
        using var run = new NetworkScenario(
            new()
            {
                Scenario = "Lithuania",
                Rounds = 144,
                IntervalMilliseconds = 600_000,
                StartAt = Noon,
            }
        );
        var observers = run.Observers;
        var minutes = new int[24 * 60];
        var sites = new HashSet<string>();
        var reports = run.Schedule(Noon, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var frame));
                if (frame.PacketType == PacketType.Advert)
                {
                    Assert.True(AdvertCodec.TryDecode(frame.Payload.AsSpan(), out var advert));
                    sites.Add(Convert.ToHexString(advert.PublicKey.AsSpan()));
                }
                minutes[(int)r.Delay.TotalMinutes]++;
                return (Frame: frame, Region: observers[r.ObserverIndex].Region, r.Rssi, r.Snr);
            })
            .ToArray();
        Assert.Equal(51, sites.Count);
        var floods = reports
            .Where(r => r.Frame.RouteType is RouteType.Flood or RouteType.TransportFlood)
            .ToArray();
        var reach = floods
            .GroupBy(r => Convert.ToHexString(r.Frame.Payload.AsSpan()))
            .Select(g => g.DistinctBy(r => r.Region).Count())
            .ToArray();
        Assert.Contains(1, reach);
        Assert.Contains(4, reach);
        var hops = floods.Select(r => (int)r.Frame.PathCount).Order().ToArray();
        Array.Sort(minutes);
        static int P95(int[] sorted) => sorted[(int)Math.Ceiling(.95 * sorted.Length) - 1];
        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        }
        Console.WriteLine(
            $"Lithuania day: {run.OriginEvents} origins, {reports.Length} reports, {reach.Count(n => n == 4)}/{reach.Length} floods heard in all four regions"
        );
        Console.WriteLine(
            $"Flood hops median/p95: {Median(hops.Select(x => (double)x))}/{P95(hops)}; reports/min median/p95/max: {Median(minutes.Select(x => (double)x))}/{P95(minutes)}/{minutes[^1]}"
        );
        Console.WriteLine(
            $"Median RSSI/SNR: {Median(reports.Select(r => (double)r.Rssi!.Value))}/{Median(reports.Select(r => r.Snr!.Value))}"
        );
    }

    [Fact]
    public void Default_run_introduces_the_Lithuania_observers_in_all_four_regions()
    {
        var options = new TrafficGeneratorOptions();
        Assert.Equal("Lithuania", options.Scenario);
        using var run = new NetworkScenario(options);
        Assert.Equal(
            new[] { "KUN", "PLQ", "SQQ", "VNO" },
            run.Observers.Select(o => o.Region).Distinct().Order()
        );
        var names = new HashSet<string>();
        foreach (var report in run.Schedule(Noon, CancellationToken.None))
        {
            Assert.True(PacketCodec.TryDecode(Convert.FromHexString(report.Raw), out var frame));
            if (frame.PacketType != PacketType.Advert)
            {
                continue;
            }
            Assert.True(AdvertCodec.TryDecode(frame.Payload.AsSpan(), out var advert));
            Assert.True(AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var data));
            Assert.NotNull(data);
            Assert.InRange(data.LatitudeMicrodegrees!.Value, 53_900_000, 56_500_000);
            Assert.InRange(data.LongitudeMicrodegrees!.Value, 20_900_000, 26_900_000);
            names.Add(data.Name!);
        }
        foreach (var observer in run.Observers)
        {
            Assert.Contains(observer.Name, names);
        }
    }

    [Fact]
    public void National_floods_detour_around_the_offline_relay_while_direct_messages_stay_local()
    {
        using var run = new NetworkScenario(new() { Scenario = "Lithuania", StartAt = Noon });
        var observers = run.Observers;
        Assert.Equal(25, observers.DistinctBy(o => o.PublicKey).Count());
        var reports = run.Schedule(Noon, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var frame));
                return (
                    Round: r.CompletedRounds!.Value - 1,
                    Observer: observers[r.ObserverIndex],
                    Frame: frame,
                    r.Rssi
                );
            })
            .ToArray();
        var texts = reports.Where(r => r.Frame.PacketType == PacketType.Text).ToArray();
        Assert.NotEmpty(texts);
        foreach (var group in texts.GroupBy(r => Convert.ToHexString(r.Frame.Payload.AsSpan())))
        {
            Assert.Single(group.Select(r => r.Observer.Region).Distinct());
            Assert.All(group, r => Assert.Equal(0, r.Frame.PathCount));
        }
        using var test = GroupChannelKey.FromHashtag("#test");
        var floods = reports
            .Where(r =>
                r.Frame.PacketType == PacketType.GroupText && r.Frame.Payload[0] == test.ChannelHash
            )
            .ToArray();
        Assert.Equal(
            new[] { "KUN", "PLQ", "SQQ", "VNO" },
            floods.Select(r => r.Observer.Region).Distinct().Order()
        );
        var paths = floods
            .Where(r => r.Observer.Name == "Kaunas")
            .GroupBy(r => r.Round)
            .OrderBy(g => g.Key)
            .ToArray();
        Assert.Equal(new[] { 0, 4, 8 }, paths.Select(g => g.Key));
        Assert.Equal(new[] { 2, 4, 2 }, paths.Select(g => g.Min(r => r.Frame.PathCount)));
        Assert.Contains(reports, r => r.Observer.Name == "Telšiai" && r.Rssi < -110);
        Assert.DoesNotContain(reports, r => r.Round is not (8 or 9) && r.Rssi < -110);
    }

    [Fact]
    public void Mobile_adverts_keep_one_identity_and_follow_simulated_time()
    {
        using var run = new NetworkScenario(
            new()
            {
                Scenario = "Lithuania",
                StartAt = Noon,
                IntervalMilliseconds = 600_000,
            }
        );
        var positions = new Dictionary<string, HashSet<int>>();
        foreach (var report in run.Schedule(Noon, CancellationToken.None).DistinctBy(r => r.Raw))
        {
            Assert.True(PacketCodec.TryDecode(Convert.FromHexString(report.Raw), out var packet));
            if (packet.PacketType != PacketType.Advert)
            {
                continue;
            }
            Assert.True(AdvertCodec.TryDecode(packet.Payload.AsSpan(), out var advert));
            Assert.True(AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var claims));
            if (claims?.Name != "LT Mobile")
            {
                continue;
            }
            var key = Convert.ToHexString(advert.PublicKey.AsSpan());
            positions.TryAdd(key, []);
            positions[key].Add(claims.LongitudeMicrodegrees!.Value);
        }
        Assert.True(Assert.Single(positions).Value.Count >= 2);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 12)]
    [InlineData(16, 36)]
    public void Local_text_activity_follows_the_Vilnius_clock(int utcHour, int expected)
    {
        var start = Noon.AddHours(utcHour - Noon.Hour);
        using var run = new NetworkScenario(new() { Scenario = "Lithuania", StartAt = start });
        var messages = run.Schedule(start, CancellationToken.None)
            .DistinctBy(r => r.Raw)
            .Count(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var packet));
                return packet.PacketType == PacketType.Text;
            });
        Assert.Equal(expected, messages);
    }
}
