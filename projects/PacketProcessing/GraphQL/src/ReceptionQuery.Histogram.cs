using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    private static readonly int[] HistogramIntervals =
    [
        900,
        1800,
        3600,
        7200,
        14400,
        28800,
        43200,
        86400,
    ];

    [Cost(10)]
    public async Task<MeshPacketReceptionHistogram> GetMeshPacketReceptionHistogramAsync(
        MeshPacketReceptionFilterInput? filter,
        [GraphQLType(typeof(CursorType))] string? refreshCursor,
        [Service] IReceptionBrowserManager reads,
        [Service] ReceptionBrowserCursor cursors,
        [Service] IClock clock,
        CancellationToken cancellationToken
    )
    {
        const string collection = "reception-histogram-v1";
        var now = clock.GetCurrentInstant();
        var requested = ReceptionBrowserFilter.FromInput(filter);
        var cursor = refreshCursor is null
            ? null
            : cursors.Decode(
                refreshCursor,
                collection,
                filter is null ? null : Fingerprint(requested.EncodeScope())
            );
        var effective = cursor is null ? requested : cursor.Filter ?? throw InvalidCursor();
        var normalized = effective.ToFilter();
        var to = normalized.ArrivedTo is { } upper && upper < now ? upper : now;
        var cutoff = now - Duration.FromDays(30);
        // An upper bound older than the histogram's lookback cannot contribute any rows.
        if (to <= cutoff)
        {
            return new(to, to, HistogramIntervals[0], true, null, []);
        }
        var from = normalized.ArrivedFrom ?? to - Duration.FromDays(1);
        var align = normalized.ArrivedFrom is null || from < cutoff;
        if (from < cutoff)
        {
            from = cutoff;
        }
        if (from >= to)
        {
            return new(to, to, HistogramIntervals[0], true, null, []);
        }
        var interval = HistogramIntervals.First(seconds =>
            BucketCount(align ? Ceil(from, seconds) : from, to, seconds) <= 120
        );
        from = align ? Ceil(from, interval) : from;
        if (from >= to)
        {
            return new(to, to, interval, true, null, []);
        }

        Instant? tail = cursor is null ? null : Parse(cursor.Time);
        var isSnapshot = tail is null || tail < from || tail >= to || cursor?.Interval != interval;
        var queryFrom = isSnapshot ? from : tail!.Value;
        var countRows = await reads.ReadHistogramAsync(
            normalized,
            queryFrom,
            to,
            interval,
            cancellationToken
        );
        var byBucket = countRows.ToLookup(row => row.Bucket);
        var buckets = ImmutableArray.CreateBuilder<MeshPacketReceptionHistogramBucket>();
        var width = Duration.FromSeconds(interval);
        for (var start = Floor(queryFrom, interval); start < to; start += width)
        {
            var end = start + width;
            var counts = byBucket[start]
                .OrderBy(row => row.Type)
                .Select(row => new MeshPacketReceptionTypeCount(
                    (LegacyPacketType?)row.Type,
                    row.Count
                ))
                .ToImmutableArray();
            buckets.Add(
                new(
                    start < queryFrom ? queryFrom : start,
                    end > to ? to : end,
                    counts.Sum(row => row.Count),
                    counts
                )
            );
        }
        var nextTail = Floor(to - Duration.Epsilon, interval) - width;
        var next =
            nextTail < from
                ? null
                : cursors.Encode(
                    new(
                        collection,
                        cursor?.Scope ?? Fingerprint(effective.EncodeScope()),
                        Guid.Empty,
                        Time: Format(nextTail),
                        Interval: interval,
                        Filter: effective
                    )
                );
        return new(from, to, interval, isSnapshot, next, buckets.ToImmutable());
    }

    private static long BucketCount(Instant from, Instant to, int seconds) =>
        from >= to
            ? 0
            : (
                Floor(to - Duration.Epsilon, seconds).ToUnixTimeSeconds()
                - Floor(from, seconds).ToUnixTimeSeconds()
            ) / seconds
                + 1;

    private static Instant Ceil(Instant time, int seconds)
    {
        var floor = Floor(time, seconds);
        return floor == time ? time : floor + Duration.FromSeconds(seconds);
    }

    private static Instant Floor(Instant time, int seconds)
    {
        var unix = time.ToUnixTimeSeconds();
        return Instant.FromUnixTimeSeconds(unix - ((unix % seconds + seconds) % seconds));
    }
}
