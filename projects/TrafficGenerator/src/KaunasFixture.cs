using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.GroupText;

namespace Pulsas.TrafficGenerator;

public class KaunasFixture : IDisposable
{
    public record ScheduledReport(
        TimeSpan Delay,
        string Raw,
        int ObserverIndex,
        int? CompletedRounds = null,
        DateTimeOffset? Timestamp = null,
        int? Rssi = -75,
        double? Snr = 8.5,
        string? Status = null
    );

    private const int PrefixWidth = 3;
    private const int Root = 0;
    private const int Hub = 1;

    // Pinned names and positions from /v1/repeaters. Only the four reciprocal
    // links to Panerys are used; reference IDs are never used as signing keys.
    internal static readonly ImmutableArray<(string Id, AdvertAppData Claims)> Repeaters =
    [
        ("root", new(NodeRole.Repeater, 54_911_080, 23_892_600, Name: "LT-KM ROOT ED")),
        ("panerys", new(NodeRole.Repeater, 54_919_662, 23_908_625, Name: "LT-KM Panerys C14A 🦗")),
        (
            "vilijampole",
            new(NodeRole.Repeater, 54_908_078, 23_871_102, Name: "LT-KM Vilijampolė FF")
        ),
        (
            "silainiai-88",
            new(NodeRole.Repeater, 54_928_910, 23_894_249, Name: "LT-KM Šilainiai 88")
        ),
        (
            "silainiai-ec",
            new(NodeRole.Repeater, 54_926_418, 23_876_064, Name: "LT-KM Šilainiai EC")
        ),
    ];
    private static readonly ImmutableArray<int> Leaves = [Root, 2, 3, 4];
    private static readonly ImmutableArray<string> ClientNames =
    [
        "Ąžuolas",
        "Rūta",
        "Živilė",
        "Šarūnas",
        "Eglė",
    ];
    private static readonly ImmutableArray<string> ChatBodies =
    [
        "Good Morning, Kaunas!",
        "Signal check from the river path.",
        "Labas vakaras! Can anyone hear me?",
        "Clear skies at the lookout today.",
        "Thanks for the relay, see you Saturday!",
        "Anyone heading toward the old town?",
        "Picking up a strong signal near the bridge.",
    ];
    private readonly ImmutableArray<AdvertSigningKey> keys;
    public long OriginEvents { get; private set; }

    internal static byte[] Seed(string id) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"Pulsas.TrafficGenerator/kaunas/v1/{id}"));

    public KaunasFixture()
    {
        var allocated = ImmutableArray.CreateBuilder<AdvertSigningKey>(Repeaters.Length);
        try
        {
            foreach (var (id, _) in Repeaters)
            {
                // Public fixture seeds keep replayed ADVERTs on the same simulated nodes, not real identities.
                allocated.Add(AdvertSigningKey.ImportSeed(Seed(id)));
            }
            keys = allocated.MoveToImmutable();
        }
        catch
        {
            foreach (var key in allocated)
            {
                key.Dispose();
            }
            throw;
        }
    }

    public ImmutableArray<ObserverIdentity> CreateObservers(
        int count,
        CancellationToken cancellationToken
    ) =>
        ObserverReports.CreateObservers(
            count,
            Convert.ToHexStringLower(keys[Root].PublicKey.AsSpan()),
            cancellationToken
        );

    public IEnumerable<ImmutableArray<string>> CreateRound(DateTimeOffset at, Random random)
    {
        var order = Enumerable.Range(0, Repeaters.Length).ToArray();
        random.Shuffle(order);
        foreach (var origin in order)
        {
            yield return CreateReports(origin, at);
        }
    }

    public IEnumerable<ScheduledReport> CreateRun(
        TrafficGeneratorOptions options,
        Func<DateTimeOffset> now,
        Random random
    )
    {
        using var chat = new KaunasChat("#test", "#lt");
        var spacing = AdvertSpacing(options);
        var halfSpacing = spacing / 2;
        var (minSlots, maxSlots) = ChatIntervals(spacing);
        var runTag = random.NextInt64();
        var slotCount = (long)options.Rounds * SlotsPerRound;
        var previousReport = TimeSpan.Zero;
        var nextChatSlot = FirstChatSlot;
        var messageIndex = 0L;
        var secondObserver = 0;
        string? secondHearing = null;
        OriginEvents = 0;

        for (var round = 0; round < options.Rounds; round++)
        {
            var adverts = CreateReports(round % Repeaters.Length, now());
            OriginEvents++;
            for (var index = 0; index < SlotsPerRound; index++)
            {
                var slot = (long)round * SlotsPerRound + index;
                var at = TimeSpan.FromTicks(slot * spacing.Ticks);
                if (index < adverts.Length)
                {
                    var completed = index == adverts.Length - 1 ? round + 1 : (int?)null;
                    yield return ReportAt(
                        at,
                        adverts[index],
                        index % options.ObserverCount,
                        completed
                    );
                }

                // Chat between ADVERT slots keeps one paced stream, including its second hearings.
                if (secondHearing is { } pending)
                {
                    secondHearing = null;
                    yield return ReportAt(at + halfSpacing, pending, secondObserver);
                }
                else if (slot == nextChatSlot && slot + 2 < slotCount)
                {
                    var attachment = (int)(messageIndex % Repeaters.Length);
                    var observer = (int)(messageIndex % options.ObserverCount);
                    var message = new GroupTextMessage(
                        checked((uint)now().ToUnixTimeSeconds()),
                        $"{ClientNames[attachment]}: {ChatBodies[(int)(messageIndex % ChatBodies.Length)]} ({runTag:x})"
                    );
                    var (first, second) = CreateChatHearings(chat, attachment, message);
                    OriginEvents++;
                    secondHearing = second;
                    secondObserver = (observer + 1) % options.ObserverCount;
                    messageIndex++;
                    nextChatSlot += random.NextInt64(minSlots, maxSlots + 1);
                    yield return ReportAt(at + halfSpacing, first, observer);
                }
            }
        }

        ScheduledReport ReportAt(TimeSpan at, string raw, int observer, int? completed = null)
        {
            var delay = at - previousReport;
            previousReport = at;
            return new(delay, raw, observer, completed);
        }
    }

    public async IAsyncEnumerable<ScheduledReport> RunAsync(
        TrafficGeneratorOptions options,
        TimeProvider time,
        Random random,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousSend = time.GetTimestamp();
        foreach (var report in CreateRun(options, time.GetUtcNow, random))
        {
            var wait = report.Delay - time.GetElapsedTime(previousSend);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, time, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            previousSend = time.GetTimestamp();
            yield return report;
        }
    }

    internal static bool SupportsRunPacing(TrafficGeneratorOptions options)
    {
        var spacing = AdvertSpacing(options);
        if (spacing < TimeSpan.FromMilliseconds(2))
        {
            return false;
        }
        var (minSlots, maxSlots) = ChatIntervals(spacing);
        // Even maximum jitter must leave room for every client and its second hearing.
        return minSlots < maxSlots
            && (long)options.Rounds * SlotsPerRound
                >= FirstChatSlot + 3 + (Repeaters.Length - 1) * maxSlots;
    }

    private static int SlotsPerRound => Repeaters.Length * Repeaters.Length;
    private static long FirstChatSlot =>
        (Repeaters.Length - 1) * SlotsPerRound + Repeaters.Length - 1;

    private static TimeSpan AdvertSpacing(TrafficGeneratorOptions options) =>
        TimeSpan.FromMilliseconds(options.IntervalMilliseconds) / SlotsPerRound;

    // Keep scheduled sends off the endpoints so ordinary timer and publish latency has some slack.
    private static (long Minimum, long Maximum) ChatIntervals(TimeSpan spacing) =>
        (
            Math.Max(2, TimeSpan.TicksPerSecond / spacing.Ticks + 1),
            (2 * TimeSpan.TicksPerSecond - 1) / spacing.Ticks
        );

    private (string First, string Second) CreateChatHearings(
        KaunasChat chat,
        int attachment,
        GroupTextMessage message
    )
    {
        var neighbors = Neighbors(attachment);
        Span<byte> first = stackalloc byte[2 * PrefixWidth];
        Span<byte> second = stackalloc byte[2 * PrefixWidth];
        var attachedPrefix = keys[attachment].PublicKey.AsSpan(..PrefixWidth);
        attachedPrefix.CopyTo(first);
        attachedPrefix.CopyTo(second);
        keys[neighbors[0]].PublicKey.AsSpan(..PrefixWidth).CopyTo(second[PrefixWidth..]);
        if (neighbors.Length > 1)
        {
            keys[neighbors[1]].PublicKey.AsSpan(..PrefixWidth).CopyTo(first[PrefixWidth..]);
        }
        return chat.EncodeHearings(
            message,
            first[..(neighbors.Length > 1 ? 2 * PrefixWidth : PrefixWidth)],
            second,
            PrefixWidth
        );
    }

    private ImmutableArray<string> CreateReports(int origin, DateTimeOffset at)
    {
        var payload = ObserverReports.SignAdvert(keys[origin], Repeaters[origin].Claims, at);
        var reports = ImmutableArray.CreateBuilder<string>(Repeaters.Length);
        reports.Add(ObserverReports.EncodeFloodAdvert(payload, pathWidth: PrefixWidth));
        Span<byte> path = stackalloc byte[2 * PrefixWidth];
        foreach (var first in Neighbors(origin))
        {
            keys[first].PublicKey.AsSpan(..PrefixWidth).CopyTo(path);
            reports.Add(
                ObserverReports.EncodeFloodAdvert(payload, path[..PrefixWidth], PrefixWidth)
            );
            foreach (var second in Neighbors(first))
            {
                if (second == origin)
                {
                    continue;
                }
                keys[second].PublicKey.AsSpan(..PrefixWidth).CopyTo(path[PrefixWidth..]);
                reports.Add(ObserverReports.EncodeFloodAdvert(payload, path, PrefixWidth));
            }
        }
        return reports.MoveToImmutable();
    }

    private static ImmutableArray<int> Neighbors(int index) => index == Hub ? Leaves : [Hub];

    public void Dispose()
    {
        foreach (var key in keys)
        {
            key.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
