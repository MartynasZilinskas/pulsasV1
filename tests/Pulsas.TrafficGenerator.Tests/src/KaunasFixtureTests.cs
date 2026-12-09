using System.Text.Json;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class KaunasFixtureTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void One_repeater_is_also_a_reporting_observer(int observerCount)
    {
        using var fixture = new KaunasFixture();
        var options = new TrafficGeneratorOptions { ObserverCount = observerCount };
        var observers = fixture.CreateObservers(options.ObserverCount, CancellationToken.None);
        var at = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

        var signers = new HashSet<string>();
        var reporters = new HashSet<string>();
        foreach (var scheduled in fixture.CreateRun(options, () => at, new Random(42)))
        {
            var observer = observers[scheduled.ObserverIndex];
            using var report = JsonDocument.Parse(
                ObserverReports.Packet(observer, scheduled.Raw, at)
            );
            var reporterKey = report.RootElement.GetProperty("origin_id").GetString()!;
            reporters.Add(reporterKey);
            Assert.True(
                PacketCodec.TryDecode(
                    Convert.FromHexString(report.RootElement.GetProperty("raw").GetString()!),
                    out var packet
                )
            );
            if (packet.PacketType != PacketType.Advert || packet.PathCount != 0)
            {
                continue;
            }

            var advert = AdvertCodec
                .Decode(packet.Payload.AsSpan())
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: value => value
                );
            Assert.True(AdvertCodec.Verify(advert));
            Assert.True(AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var claims));
            var data = Assert.IsType<AdvertAppData>(claims);
            Assert.Equal(NodeRole.Repeater, data.Role);
            signers.Add(Convert.ToHexStringLower(advert.PublicKey.AsSpan()));
            if (data.Name == "LT-KM ROOT ED")
            {
                var reportingKey = Convert.FromHexString(reporterKey);
                Assert.Equal(32, reportingKey.Length);
                Assert.Equal(advert.PublicKey.ToArray(), reportingKey);
            }
        }

        Assert.Equal(5, signers.Count);
        Assert.Equal(observerCount, reporters.Count);
        var sharedKey = Assert.Single(signers.Intersect(reporters));
        using var status = JsonDocument.Parse(ObserverReports.Status(observers[0], "online", at));
        Assert.Equal(sharedKey, status.RootElement.GetProperty("origin_id").GetString());
    }

    [Fact]
    public void Rounds_shuffle_five_signers_and_encode_independent_branches()
    {
        using var fixture = new KaunasFixture();
        using var restarted = new KaunasFixture();
        var at = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var random = new Random(42);
        var first = ReadRound(fixture, at);
        var second = ReadRound(fixture, at.AddSeconds(1));

        Assert.False(first.Select(item => item.Key).SequenceEqual(second.Select(item => item.Key)));
        Assert.Equal(5, first.Select(item => item.Key).Distinct().Count());
        Assert.Equal(5, first.Select(item => item.Key[..6]).Distinct().Count());
        var a = first.Single(item => item.Name == "LT-KM ROOT ED");
        var b = first.Single(item => item.Name == "LT-KM Panerys C14A 🦗");
        var c = first.Single(item => item.Name == "LT-KM Vilijampolė FF");
        var d = first.Single(item => item.Name == "LT-KM Šilainiai 88");
        var e = first.Single(item => item.Name == "LT-KM Šilainiai EC");
        Assert.Equal(
            new[] { "", a.Key[..6], c.Key[..6], d.Key[..6], e.Key[..6] }.Order(),
            b.Paths.Order()
        );
        Assert.Equal(
            new[]
            {
                "",
                b.Key[..6],
                b.Key[..6] + c.Key[..6],
                b.Key[..6] + d.Key[..6],
                b.Key[..6] + e.Key[..6],
            }.Order(),
            a.Paths.Order()
        );
        foreach (var advert in second.Concat(ReadRound(restarted, at.AddSeconds(2))))
        {
            Assert.Equal(first.Single(item => item.Name == advert.Name).Paths, advert.Paths);
            Assert.Equal(first.Single(item => item.Name == advert.Name).Key, advert.Key);
        }

        (string Name, string Key, string[] Paths)[] ReadRound(
            KaunasFixture fixture,
            DateTimeOffset time
        ) =>
            fixture
                .CreateRound(time, random)
                .Select(reports =>
                {
                    var packets = reports
                        .Select(raw =>
                        {
                            Assert.True(
                                PacketCodec.TryDecode(Convert.FromHexString(raw), out var packet)
                            );
                            Assert.Equal(RouteType.Flood, packet.RouteType);
                            Assert.Equal(PacketType.Advert, packet.PacketType);
                            Assert.Equal(3, packet.PathWidth);
                            return packet;
                        })
                        .ToArray();
                    Assert.All(packets, packet =>
                        Assert.Equal(
                            packets[0].Payload.AsSpan().ToArray(),
                            packet.Payload.AsSpan().ToArray()
                        )
                    );
                    var advert = AdvertCodec
                        .Decode(packets[0].Payload.AsSpan())
                        .Match(
                            left: error => throw new InvalidOperationException(error.ToString()),
                            right: value => value
                        );
                    Assert.True(AdvertCodec.Verify(advert));
                    Assert.True(
                        AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var data)
                    );
                    Assert.NotNull(data);
                    Assert.NotNull(data.LatitudeMicrodegrees);
                    Assert.NotNull(data.LongitudeMicrodegrees);
                    return (
                        data.Name!,
                        Convert.ToHexStringLower(advert.PublicKey.AsSpan()),
                        packets
                            .Select(packet => Convert.ToHexStringLower(packet.Path.AsSpan()))
                            .ToArray()
                    );
                })
                .ToArray();
    }
}
