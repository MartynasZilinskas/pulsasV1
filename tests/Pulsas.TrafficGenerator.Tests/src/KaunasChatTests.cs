using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class KaunasChatTests
{
    private static readonly TrafficGeneratorOptions Scenario = new() { Scenario = "Kaunas" };

    [Fact]
    public void Default_run_introduces_all_repeaters_before_interleaving_scoped_chat()
    {
        Assert.True(Scenario.IsValid());
        using var fixture = new KaunasFixture();
        using var key = GroupChannelKey.FromHashtag("#test");
        var at = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var elapsed = TimeSpan.Zero;
        var reports = fixture
            .CreateRun(Scenario, () => at + elapsed, new FixtureRandom())
            .Select(report =>
            {
                elapsed += report.Delay;
                Assert.True(
                    PacketCodec.TryDecode(Convert.FromHexString(report.Raw), out var packet)
                );
                return (At: elapsed, Packet: packet, Report: report);
            })
            .ToArray();
        var adverts = reports.Where(item => item.Packet.PacketType == PacketType.Advert).ToArray();
        Assert.All(reports.Take(25), item =>
            Assert.Equal(PacketType.Advert, item.Packet.PacketType)
        );
        Assert.Equal(PacketType.GroupText, reports[25].Packet.PacketType);
        Assert.Equal(60, adverts.Length);
        Assert.Equal(
            Enumerable.Range(1, Scenario.Rounds),
            adverts
                .Where(item => item.Report.CompletedRounds.HasValue)
                .Select(item => item.Report.CompletedRounds!.Value)
        );
        var waves = adverts.Chunk(5).ToArray();
        Assert.Equal(
            Enumerable.Range(0, 12).Select(round => TimeSpan.FromSeconds(round * 5)),
            waves.Select(wave => wave[0].At)
        );
        foreach (var wave in waves)
        {
            Assert.Equal(0, wave[0].Packet.PathCount);
            Assert.Equal(
                Enumerable.Range(0, 5).Select(index => TimeSpan.FromMilliseconds(200 * index)),
                wave.Select(hearing => hearing.At - wave[0].At)
            );
            Assert.All(wave, hearing =>
                Assert.Equal(wave[0].Packet.Payload.ToArray(), hearing.Packet.Payload.ToArray())
            );
        }
        foreach (var round in Enumerable.Range(5, Scenario.Rounds - 5))
        {
            var start = TimeSpan.FromSeconds(round * 5);
            var inRound = reports
                .Where(item => item.At >= start && item.At < start.Add(TimeSpan.FromSeconds(5)))
                .ToArray();
            Assert.Equal(5, inRound.Count(item => item.Packet.PacketType == PacketType.Advert));
            Assert.Contains(inRound, item => item.Packet.PacketType == PacketType.GroupText);
        }
        Assert.True(reports[^1].At >= TimeSpan.FromSeconds(55));
        Assert.True(reports[^1].At < TimeSpan.FromSeconds(60));
        Assert.All(reports.Skip(1), item =>
            Assert.InRange(item.Report.Delay.TotalMilliseconds, 100, 4200)
        );

        var prefixes = new[]
        {
            "LT-KM ROOT ED",
            "LT-KM Panerys C14A 🦗",
            "LT-KM Vilijampolė FF",
            "LT-KM Šilainiai 88",
            "LT-KM Šilainiai EC",
        }
            .Select(name =>
                adverts
                    .Take(25)
                    .Where(item => item.Packet.PathCount == 0)
                    .Select(item =>
                        AdvertCodec
                            .Decode(item.Packet.Payload.AsSpan())
                            .Match(
                                left: error =>
                                    throw new InvalidOperationException(error.ToString()),
                                right: advert => advert
                            )
                    )
                    .Single(advert =>
                        AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var data)
                        && data?.Name == name
                    )
            )
            .Select(advert => Convert.ToHexString(advert.PublicKey.AsSpan(..3)))
            .ToArray();

        var messages = reports
            .Where(item => item.Packet.PacketType == PacketType.GroupText)
            .Chunk(2)
            .ToArray();
        Assert.InRange(messages.Length, 5, 60);
        Assert.Equal(Scenario.Rounds + messages.Length, fixture.OriginEvents);
        var gaps = messages
            .Zip(messages.Skip(1), (left, right) => (right[0].At - left[0].At).TotalSeconds)
            .ToArray();
        Assert.All(gaps, gap => Assert.InRange(gap, 1, 2));
        Assert.True(gaps.Distinct().Count() > 1);
        var clientNames = new[] { "Ąžuolas", "Rūta", "Živilė", "Šarūnas", "Eglė" };
        var bodies = new HashSet<string>();

        for (var index = 0; index < messages.Length; index++)
        {
            Assert.Equal(2, messages[index].Length);
            var first = messages[index][0];
            var second = messages[index][1];
            var client = index % prefixes.Length;
            var attachment = prefixes[client];
            var paths = messages[index]
                .Select(item => Convert.ToHexString(item.Packet.Path.AsSpan()));
            Assert.Equal(
                client == 1
                    ? [attachment + prefixes[2], attachment + prefixes[0]]
                    : new[] { attachment, attachment + prefixes[1] },
                paths
            );
            Assert.All(messages[index], item =>
            {
                Assert.Equal(RouteType.TransportFlood, item.Packet.RouteType);
                Assert.Equal(3, item.Packet.PathWidth);
            });
            Assert.NotEqual(first.Report.ObserverIndex, second.Report.ObserverIndex);
            Assert.Equal(TimeSpan.FromMilliseconds(200), second.At - first.At);
            Assert.Equal(first.Packet.Payload.ToArray(), second.Packet.Payload.ToArray());
            Assert.Equal(
                first.Packet.TransportCodes.ToArray(),
                second.Packet.TransportCodes.ToArray()
            );
            var decoded = GroupTextCodec
                .Decode(first.Packet.Payload.AsSpan(), key)
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: message => message
                );
            Assert.StartsWith($"{clientNames[client]}: ", decoded.Text);
            Assert.EndsWith(" (2a)", decoded.Text);
            bodies.Add(decoded.Text[(clientNames[client].Length + 2)..^5]);
        }
        Assert.Contains("Good Morning, Kaunas!", bodies);
        Assert.InRange(bodies.Count, 5, 8);

        // Keep the independent wire vector separate from the development corpus.
        var wire = Convert.FromHexString(
            "D93AAD88FC8AD97A0DCB8B5932272D320CA3228A5C99E19953FF8BE8305A0F83018E3C755868801E28F4517C519E4584AA2C4D"
        );
        Assert.Equal(
            "Kaunas client 1: Synthetic message 1 (2a)",
            GroupTextCodec
                .Decode(wire, key)
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: message => message.Text
                )
        );
    }

    [Fact]
    public async Task Cancelling_a_paced_run_releases_its_pending_delay_without_yielding_another_report()
    {
        using var fixture = new KaunasFixture();
        using var cancellation = new CancellationTokenSource();
        var clock = new FrozenClock();
        await using var run = fixture
            .RunAsync(Scenario, clock, new FixtureRandom(), cancellation.Token)
            .GetAsyncEnumerator();
        Assert.True(await run.MoveNextAsync());
        var pending = run.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        Assert.Equal(TimeSpan.FromMilliseconds(200), clock.Delay);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(clock.TimerDisposed);
    }

    private class FrozenClock : TimeProvider, ITimer
    {
        public TimeSpan Delay { get; private set; }
        public bool TimerDisposed { get; private set; }

        public override long GetTimestamp() => 0;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            Delay = dueTime;
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => TimerDisposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private class FixtureRandom() : Random(42)
    {
        public override long NextInt64() => 42;
    }
}
