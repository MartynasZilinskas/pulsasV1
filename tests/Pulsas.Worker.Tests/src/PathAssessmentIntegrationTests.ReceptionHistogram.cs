using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using NodaTime.Text;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Reception_histogram_shares_filter_membership_and_refreshes_only_the_tail()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using var db = database.CreateDbContext();
        db.Regions.Add(
            new()
            {
                Id = Guid.CreateVersion7(),
                Code = "ALT",
                CountryCode = "LT",
            }
        );
        await db.SaveChangesAsync(token);

        using var observer = AdvertSigningKey.Generate();
        using var other = AdvertSigningKey.Generate();
        using var advertiser = AdvertSigningKey.Generate();
        var now = DateTimeOffset.UtcNow;
        var edge = DateTimeOffset
            .FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 900 * 900)
            .AddHours(-2);
        var from = edge.AddTicks(1);
        var second = edge.AddMinutes(15);
        var third = edge.AddMinutes(30);
        var to = edge.AddMinutes(45);
        var advert = SignedAdvertWithFirstHop(advertiser, edge, [0x11]);
        var reserved = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, (PacketType)12, [1, 2, 3])
        );

        await ReceiveAndProcessAsync(database, observer, advert, edge, token);
        var firstMatch = await ReceiveAndProcessAsync(
            database,
            observer,
            advert,
            edge.AddTicks(10),
            token
        );
        var secondMatch = await ReceiveAndProcessAsync(database, observer, advert, second, token);
        var upperEdge = await ReceiveAndProcessAsync(database, observer, advert, to, token);
        await ReceiveAndProcessAsync(database, observer, advert, to.AddTicks(10), token);
        await ReceiveAndProcessAsync(database, other, advert, second.AddSeconds(1), token);
        var otherRegion = await ReceiveAndProcessAsync(
            database,
            observer,
            advert,
            second.AddSeconds(2),
            token
        );
        var reservedId = await ReceiveAndProcessAsync(
            database,
            observer,
            reserved,
            second.AddSeconds(3),
            token
        );
        var unclassified = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, [0xff], unclassified, second.AddSeconds(4), token);
        Assert.True(
            await CreateProcessor(database, db)
                .ProcessNextAsync(database.Options.IngestionQueue, token)
        );

        await db
            .MeshPacketReceptions.Where(row => row.Id == otherRegion)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.RegionCode, "ALT"), token);
        await db
            .MeshPacketReceptions.Where(row => row.Id == firstMatch)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => row.HeardAt, Instant.FromDateTimeOffset(edge)),
                token
            );
        var observerId = await db
            .MeshPacketReceptions.Where(row => row.Id == firstMatch)
            .Select(row => row.ObserverId)
            .SingleAsync(token);

        var assertAggregate = false;
        var reads = new TrafficReadInterceptor(command =>
        {
            if (!assertAggregate)
            {
                return;
            }
            Assert.Contains("date_bin(", command.CommandText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("GROUP BY", command.CommandText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("count(*)", command.CommandText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("LEFT JOIN", command.CommandText, StringComparison.OrdinalIgnoreCase);
        });
        await using var gateway = BuildTrafficGateway(database, reads);
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };

        var observerIds = new[] { observerId };
        var regionCodes = new[] { "TST" };
        var allTypes = await ReadAndCompareAsync(
            [],
            to,
            [unclassified, reservedId, secondMatch, firstMatch]
        );
        AssertHistogramBucket(
            allTypes.GetProperty("buckets")[1],
            second,
            third,
            [(null, 1), ("ADVERT", 1), ("RESERVED12", 1)]
        );

        var histogram = await ReadAndCompareAsync(["ADVERT"], to, [secondMatch, firstMatch]);
        Assert.True(histogram.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(900, histogram.GetProperty("intervalSeconds").GetInt32());
        var buckets = histogram.GetProperty("buckets");
        Assert.Equal(3, buckets.GetArrayLength());
        AssertHistogramBucket(buckets[0], from, second, [("ADVERT", 1)]);
        AssertHistogramBucket(buckets[1], second, third, [("ADVERT", 1)]);
        AssertHistogramBucket(buckets[2], third, to, []);

        var preciseUpper = to.AddTicks(1);
        var partial = await ReadAndCompareAsync(
            ["ADVERT"],
            preciseUpper,
            [upperEdge, secondMatch, firstMatch]
        );
        AssertHistogramBucket(partial.GetProperty("buckets")[3], to, preciseUpper, [("ADVERT", 1)]);

        var refreshCursor = histogram.GetProperty("nextRefreshCursor").GetString();
        Assert.NotNull(refreshCursor);
        await ReceiveAndProcessAsync(database, observer, advert, third, token);
        var refresh = await ReadHistogramAsync(null, refreshCursor);
        Assert.False(refresh.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(from, refresh.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(to, refresh.GetProperty("to").GetDateTimeOffset());
        var tail = refresh.GetProperty("buckets");
        Assert.Equal(2, tail.GetArrayLength());
        AssertHistogramBucket(tail[0], second, third, [("ADVERT", 1)]);
        AssertHistogramBucket(tail[1], third, to, [("ADVERT", 1)]);

        // The opt-in historical mode keeps ranges that cross the legacy lookback and
        // still reads the same nullable packet-type groups in one provider command.
        var broadFrom = Instant.FromDateTimeOffset(from.AddDays(-60));
        var broadTo = Instant.FromDateTimeOffset(to.AddTicks(1));
        var before = reads.Count;
        assertAggregate = true;
        var broad = await ReadHistogramAsync(
            new
            {
                observerIds,
                regionCodes,
                arrivedFrom = InstantPattern.ExtendedIso.Format(broadFrom),
                arrivedTo = InstantPattern.ExtendedIso.Format(broadTo),
            },
            window: "HISTORICAL"
        );
        Assert.Equal(before + 1, reads.Count);
        Assert.Equal(broadFrom.ToDateTimeOffset(), broad.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(broadTo.ToDateTimeOffset(), broad.GetProperty("to").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, broad.GetProperty("nextRefreshCursor").ValueKind);
        Assert.InRange(broad.GetProperty("buckets").GetArrayLength(), 1, 120);
        var broadCounts = broad
            .GetProperty("buckets")
            .EnumerateArray()
            .SelectMany(bucket => bucket.GetProperty("packetTypes").EnumerateArray())
            .ToLookup(row => row.GetProperty("packetType").GetString());
        Assert.Equal(1, broadCounts[null].Sum(row => row.GetProperty("count").GetInt64()));
        Assert.Equal(1, broadCounts["RESERVED12"].Sum(row => row.GetProperty("count").GetInt64()));
        Assert.Equal(5, broadCounts["ADVERT"].Sum(row => row.GetProperty("count").GetInt64()));

        async Task<JsonElement> ReadAndCompareAsync(
            string[] packetTypes,
            DateTimeOffset upper,
            Guid[] expectedIds
        )
        {
            const string pageQuery = """
                query ($filter: MeshPacketReceptionFilterInput) {
                  meshPacketReceptions(filter: $filter) { edges { node { id } } }
                }
                """;
            const string trafficQuery = """
                query ($from: Instant!, $to: Instant!, $filter: MeshTrafficFilterInput) {
                  meshTrafficSummary(from: $from, to: $to, filter: $filter) { receptionCount }
                }
                """;
            var filter = new
            {
                observerIds,
                regionCodes,
                packetTypes,
                arrivedFrom = InstantPattern.ExtendedIso.Format(Instant.FromDateTimeOffset(from)),
                arrivedTo = InstantPattern.ExtendedIso.Format(Instant.FromDateTimeOffset(upper)),
            };
            var page = await PostGraphqlQueryAsync(client, pageQuery, new { filter }, token);
            var traffic = await PostTrafficQueryAsync(
                client,
                trafficQuery,
                from,
                upper,
                new
                {
                    observerIds,
                    regionCodes,
                    packetTypes,
                },
                token
            );
            var ids = Field(page, "meshPacketReceptions")
                .GetProperty("edges")
                .EnumerateArray()
                .Select(row => row.GetProperty("node").GetProperty("id").GetGuid())
                .ToArray();
            Assert.Equal(expectedIds, ids);
            Assert.Equal(
                expectedIds.LongLength,
                Field(traffic, "meshTrafficSummary").GetProperty("receptionCount").GetInt64()
            );
            var snapshot = await ReadHistogramAsync(filter);
            Assert.Equal(
                expectedIds.LongLength,
                snapshot
                    .GetProperty("buckets")
                    .EnumerateArray()
                    .Sum(bucket => bucket.GetProperty("count").GetInt64())
            );
            return snapshot;
        }

        async Task<JsonElement> ReadHistogramAsync(
            object? filter,
            string? refreshCursor = null,
            string? window = null
        )
        {
            const string query = """
                query ($filter: MeshPacketReceptionFilterInput, $refreshCursor: Cursor, $window: MeshPacketReceptionHistogramWindow) {
                  meshPacketReceptionHistogram(filter: $filter, refreshCursor: $refreshCursor, window: $window) {
                    from to intervalSeconds isSnapshot nextRefreshCursor
                    buckets { from to count packetTypes { packetType count } }
                  }
                }
                """;
            var result = await PostGraphqlQueryAsync(
                client,
                query,
                new
                {
                    filter,
                    refreshCursor,
                    window,
                },
                token
            );
            return Field(result, "meshPacketReceptionHistogram");
        }

        static JsonElement Field(JsonElement result, string field)
        {
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty(field);
        }
    }

    private static void AssertHistogramBucket(
        JsonElement bucket,
        DateTimeOffset from,
        DateTimeOffset to,
        (string? Type, long Count)[] expected
    )
    {
        Assert.Equal(from, bucket.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(to, bucket.GetProperty("to").GetDateTimeOffset());
        Assert.Equal(expected.Sum(row => row.Count), bucket.GetProperty("count").GetInt64());
        Assert.Equal(
            expected,
            bucket
                .GetProperty("packetTypes")
                .EnumerateArray()
                .Select(row =>
                    (row.GetProperty("packetType").GetString(), row.GetProperty("count").GetInt64())
                )
        );
    }
}
