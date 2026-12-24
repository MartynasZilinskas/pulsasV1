using System.Collections.Immutable;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public partial class ReceptionQuery
{
    private delegate Task<ImmutableArray<HistogramCount>> HistogramRead(
        ReceptionFilter filter,
        Instant from,
        Instant to,
        long seconds,
        CancellationToken cancellationToken
    );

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
        [GraphQLDescription("Packets window. Omit for legacy reception browser behavior.")]
            MeshPacketReceptionHistogramWindow? window,
        [Service] IReceptionBrowserManager reads,
        [Service] ReceptionBrowserCursor cursors,
        [Service] IClock clock,
        CancellationToken cancellationToken
    )
    {
        const string collection = "reception-histogram-v1";
        var now = clock.GetCurrentInstant();
        var requested = ReceptionBrowserFilter.FromInput(filter);
        if (window is { } packetsWindow)
        {
            return await ReadPacketsHistogramAsync(
                requested,
                packetsWindow,
                refreshCursor,
                now,
                reads.ReadHistogramAsync,
                cursors,
                cancellationToken
            );
        }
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
        var isSnapshot =
            normalized.Forwarding != null
            || tail is null
            || tail < from
            || tail >= to
            || cursor?.Interval != interval;
        var queryFrom = isSnapshot ? from : tail!.Value;
        var countRows = await reads.ReadHistogramAsync(
            normalized,
            queryFrom,
            to,
            interval,
            cancellationToken
        );
        var width = Duration.FromSeconds(interval);
        var nextTail = Floor(to - Duration.Epsilon, interval) - width;
        var next =
            nextTail < from
                ? null
                : cursors.TryEncode(
                    new(
                        collection,
                        cursor?.Scope ?? Fingerprint(effective.EncodeScope()),
                        Guid.Empty,
                        Time: Format(nextTail),
                        Interval: interval,
                        Filter: effective
                    )
                );
        return new(
            from,
            to,
            interval,
            isSnapshot,
            next,
            BuildHistogramBuckets(queryFrom, to, interval, countRows)
        );
    }

    [Cost(MeshPacketPayload.ReadCost)]
    public Task<MeshPacketReceptionHistogram> GetMeshPacketGroupHistogramAsync(
        MeshPacketReceptionHistogramWindow window,
        MeshPacketReceptionFilterInput? filter,
        [Service] IMeshPacketGroupReadManager reads,
        [Service] IClock clock,
        CancellationToken cancellationToken
    ) =>
        ReadPacketsHistogramAsync(
            ReceptionBrowserFilter.FromInput(filter),
            window,
            null,
            clock.GetCurrentInstant(),
            reads.ReadHistogramAsync,
            null,
            cancellationToken
        );

    private static async Task<MeshPacketReceptionHistogram> ReadPacketsHistogramAsync(
        ReceptionBrowserFilter filter,
        MeshPacketReceptionHistogramWindow window,
        string? refreshCursor,
        Instant now,
        HistogramRead read,
        ReceptionBrowserCursor? cursors,
        CancellationToken cancellationToken
    )
    {
        var normalized = filter.ToFilter();
        if (window == MeshPacketReceptionHistogramWindow.Historical)
        {
            if (normalized.ArrivedFrom is not { } lower || normalized.ArrivedTo is not { } upper)
            {
                throw Error(
                    "INVALID_INPUT",
                    "A historical histogram requires both arrival bounds."
                );
            }
            if (refreshCursor is not null)
            {
                throw InvalidCursor();
            }

            long seconds = HistogramIntervals.FirstOrDefault(interval =>
                BucketCount(lower, upper, interval) <= TrafficBuckets.MaximumBuckets
            );
            if (seconds == 0)
            {
                seconds = HistogramIntervals[^1];
                while (BucketCount(lower, upper, seconds) > TrafficBuckets.MaximumBuckets)
                {
                    seconds *= 2;
                }
            }
            var history = await read(normalized, lower, upper, seconds, cancellationToken);
            return new(
                lower,
                upper,
                seconds,
                true,
                null,
                BuildHistogramBuckets(lower, upper, seconds, history)
            );
        }

        if (normalized.ArrivedFrom is not null || normalized.ArrivedTo is not null)
        {
            throw Error("INVALID_INPUT", "A rolling histogram does not accept arrival bounds.");
        }
        var days = window switch
        {
            MeshPacketReceptionHistogramWindow.RollingDay => 1,
            MeshPacketReceptionHistogramWindow.RollingWeek => 7,
            MeshPacketReceptionHistogramWindow.RollingMonth => 30,
            _ => throw Error("INVALID_INPUT", "Unknown histogram window."),
        };
        var span = Duration.FromDays(days);
        var intervalSeconds = HistogramIntervals.First(seconds =>
            days * (86_400 / seconds) <= TrafficBuckets.MaximumBuckets
        );
        var width = Duration.FromSeconds(intervalSeconds);
        var open = Floor(now, intervalSeconds);
        var to = open + width;
        var from = to - span;
        const string collection = "packets-histogram-v1";
        var scope = Fingerprint($"{window}:{intervalSeconds}:{filter.EncodeScope()}");
        var queryFrom = from;
        var isSnapshot = true;
        if (refreshCursor is not null && cursors is not null)
        {
            var previousOpen = Parse(cursors.Decode(refreshCursor, collection, scope).Time) + width;
            if (normalized.Forwarding == null && previousOpen >= from && previousOpen <= open)
            {
                queryFrom = previousOpen;
                isSnapshot = false;
            }
        }

        var rows =
            queryFrom < now
                ? await read(normalized, queryFrom, now, intervalSeconds, cancellationToken)
                : [];
        var next = cursors?.Encode(new(collection, scope, Guid.Empty, Time: Format(open - width)));
        return new(
            from,
            to,
            intervalSeconds,
            isSnapshot,
            next,
            BuildHistogramBuckets(queryFrom, to, intervalSeconds, rows)
        )
        {
            SampledAt = now,
        };
    }

    private static ImmutableArray<MeshPacketReceptionHistogramBucket> BuildHistogramBuckets(
        Instant from,
        Instant to,
        long intervalSeconds,
        ImmutableArray<HistogramCount> rows
    )
    {
        var byBucket = rows.ToLookup(row => row.Bucket);
        return
        [
            .. TrafficBuckets
                .Enumerate(from, to, intervalSeconds)
                .Select(bucket =>
                {
                    var counts = byBucket[bucket.Start]
                        .OrderBy(row => row.Type)
                        .Select(row => new MeshPacketReceptionTypeCount(
                            (LegacyPacketType?)row.Type,
                            row.Count
                        ))
                        .ToImmutableArray();
                    return new MeshPacketReceptionHistogramBucket(
                        bucket.From,
                        bucket.To,
                        counts.Sum(row => row.Count),
                        counts
                    );
                }),
        ];
    }

    private static long BucketCount(Instant from, Instant to, long seconds) =>
        from >= to
            ? 0
            : (
                TrafficBuckets.BinIndex(to - Duration.Epsilon, seconds)
                - TrafficBuckets.BinIndex(from, seconds)
                + 1
            );

    private static Instant Ceil(Instant time, int seconds)
    {
        var floor = Floor(time, seconds);
        return floor == time ? time : floor + Duration.FromSeconds(seconds);
    }

    private static Instant Floor(Instant time, int seconds)
    {
        return Instant.FromUnixTimeSeconds(TrafficBuckets.BinIndex(time, seconds) * seconds);
    }
}
