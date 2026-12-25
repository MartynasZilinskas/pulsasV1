using System.Buffers.Text;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Packet_search_aliases_grow_one_character_and_backfill_leaves_winners_intact()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        await using var seed = database.CreateDbContext();
        var content = new StoredPacketContent
        {
            Id = Guid.CreateVersion7(),
            Type = PacketType.Advert,
            Payload = [1],
            PayloadHash = new byte[32],
            SignatureVerification = new() { Status = AdvertSignatureStatus.Verified },
            VerifiedAdvertKey = new string('a', 64),
            VerifiedAdvertName = "ŽEMYNA 000000000",
            PayloadFacts = new(
                PublicKey: new string('a', 64),
                Advert: new(1, "Z\u030Cemyna 000000000", 2, null, null)
            ),
        };
        seed.PacketContents.Add(content);
        var first = Frame(1);
        var second = Frame(2);
        var third = Frame(3);
        await seed.SaveChangesAsync(token);

        // The fixture supplies digests with colliding prefixes instead of manufacturing SHA-256 collisions.
        await using var a = database.CreateDbContext();
        var write = new AliasWriteSignal();
        await using var b = database.CreateDbContext(write);
        await using var txA = await a.Database.BeginTransactionAsync(token);
        await using var txB = await b.Database.BeginTransactionAsync(token);
        Assert.True(await PacketAliasDelivery.TryIssueAsync(a, first.Id, token));
        var concurrent = PacketAliasDelivery.TryIssueAsync(b, second.Id, token);
        await write.Started.Task.WaitAsync(token);
        await txA.CommitAsync(token);
        Assert.True(await concurrent);
        await txB.CommitAsync(token);

        Assert.Equal(
            ((Guid?)third.Id, 0),
            await PacketSearchBackfill.FillAliasesAsync(seed, null, 2, token)
        );
        Assert.Null((await PacketSearchBackfill.FillAliasesAsync(seed, null, 2, token)).Next);
        Assert.Equal(
            ((Guid?)content.Id, 0),
            await PacketSearchBackfill.FillAdvertsAsync(seed, null, 2, token)
        );
        Assert.Null((await PacketSearchBackfill.FillAdvertsAsync(seed, content.Id, 2, token)).Next);
        var aliases = await seed
            .MeshPackets.AsNoTracking()
            .ToDictionaryAsync(row => row.Id, row => row.DisplayAlias, token);
        Assert.Equal("0000000000", aliases[first.Id]);
        Assert.Equal("00000000000", aliases[second.Id]);
        Assert.Equal("000000000000", aliases[third.Id]);
        var projected = await seed.PacketContents.AsNoTracking().SingleAsync(token);
        Assert.Equal("zemyna 000000000", projected.VerifiedAdvertName);
        Assert.Equal("Z\u030Cemyna 000000000", projected.PayloadFacts?.Advert?.Name);

        var observer = new StoredObserver { Id = Guid.CreateVersion7(), PublicKey = new byte[32] };
        var broker = new StoredBroker
        {
            Id = Guid.CreateVersion7(),
            Name = "test",
            Endpoint = "test",
        };
        var older = Hearing(first, 2, 1);
        var newer = Hearing(first, 2, 2);
        var other = Hearing(second, 1, 3);
        await seed.SaveChangesAsync(token);
        var reads = new ReceptionReadManager(database, database.Policy);
        Assert.Equal([newer.Id, older.Id], await Find("0000000000"));
        Assert.Equal([newer.Id, older.Id, other.Id], await Find("000000000"));
        Assert.Equal([newer.Id, older.Id], await Find(first.ShortHash));
        Assert.Empty(await Find(first.ShortHash.ToLowerInvariant()));
        var wireHash = Convert.ToHexString(first.PacketHash);
        Assert.Equal([newer.Id, older.Id], await Find(wireHash));
        Assert.Equal([newer.Id, older.Id, other.Id], await Find(new string('A', 64)));
        Assert.Equal([newer.Id, older.Id, other.Id], await Find("z\u030Cem"));
        Assert.Equal([newer.Id, older.Id, other.Id], await Find("Žem"));
        Assert.Equal([newer.Id, older.Id, other.Id], await Find("ZEM"));
        Assert.Empty(await Find("\u030C"));
        var next = new Position(newer.ArrivedAt, newer.Id);
        Assert.Equal([older.Id], await Find("0000000000", next));

        // Keep the synthetic Unix-epoch hearings inside the Gateway's detail window.
        await using var gateway = BuildTrafficGateway(
            database,
            new TrafficReadInterceptor(),
            DateTimeOffset.UnixEpoch.AddDays(1)
        );
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string query = """
            query ($search: MeshPacketSearchInput!, $filter: MeshPacketReceptionFilterInput!,
                   $first: Int, $last: Int, $after: Cursor, $before: Cursor, $around: ID) {
              meshPacketReceptions(search: $search, filter: $filter, first: $first, last: $last,
                                   after: $after, before: $before, aroundReceptionId: $around) {
                edges { node { id packet { ... on MeshPacket { displayAlias } } } }
                pageInfo { startCursor endCursor hasNextPage hasPreviousPage }
              }
            }
            """;
        var head = await PageAsync(first: 1);
        AssertPage(head, hasNext: true, hasPrevious: false, newer.Id);
        Assert.Equal(
            "0000000000",
            head.GetProperty("edges")[0]
                .GetProperty("node")
                .GetProperty("packet")
                .GetProperty("displayAlias")
                .GetString()
        );

        // The digest identifies the first frame; the same bytes as a public key identify both frames.
        await seed
            .PacketContents.Where(row => row.Id == content.Id)
            .ExecuteUpdateAsync(
                set => set.SetProperty(row => row.VerifiedAdvertKey, wireHash.ToLowerInvariant()),
                token
            );
        Assert.Equal([newer.Id, older.Id, other.Id], await Find(wireHash));

        var oneKey = Frame(4, WithKey(4, "00abcd"));
        var one = Hearing(oneKey, 5, 4);
        var again = Hearing(oneKey, 5, 5);
        var secondKey = Hearing(Frame(5, WithKey(5, "00abcd")), 6, 6);
        var twoBytes = Hearing(Frame(6, WithKey(6, "00abef")), 7, 7);
        var oneByte = Hearing(Frame(7, WithKey(7, "00feff")), 8, 8);
        var literal = Hearing(
            Frame(8, WithKey(8, "ff00abcd", name: "node 00abcd g-12345678")),
            9,
            9
        );
        Hearing(Frame(9, WithKey(9, "ff00abcd")), 10, 10);
        Hearing(Frame(10, WithKey(10, "00abcd", verified: false)), 11, 11);
        await seed.SaveChangesAsync(token);
        Assert.Equal([literal.Id], await Find("G-12345678"));
        foreach (var term in new[] { "00abcd", "00ABCD" })
        {
            Assert.Equal([literal.Id, secondKey.Id, again.Id, one.Id], await Find(term, from: 5));
        }
        foreach (var term in new[] { "00ab", "00AB" })
        {
            Assert.Equal(
                [literal.Id, twoBytes.Id, secondKey.Id, again.Id, one.Id],
                await Find(term, from: 5)
            );
        }
        Assert.Equal(
            [literal.Id, oneByte.Id, twoBytes.Id, secondKey.Id, again.Id, one.Id],
            await Find("00", from: 5)
        );
        Assert.Empty(await Find("beef", from: 5));
        Assert.Empty(await Find("00abef0", from: 5));
        var secondPage = await PageAsync(first: 1, after: Cursor(head, "endCursor"));
        AssertPage(secondPage, hasNext: false, hasPrevious: false, older.Id);
        var empty = await PageAsync(first: 1, after: Cursor(secondPage, "endCursor"));
        AssertPage(empty, hasNext: false, hasPrevious: false);
        AssertPage(
            await PageAsync(last: 2),
            hasNext: false,
            hasPrevious: false,
            newer.Id,
            older.Id
        );
        AssertPage(
            await PageAsync(last: 1, before: Cursor(secondPage, "startCursor")),
            hasNext: true,
            hasPrevious: false,
            newer.Id
        );
        AssertPage(
            await PageAsync(first: 1, around: older.Id),
            hasNext: false,
            hasPrevious: true,
            older.Id
        );
        AssertPage(
            await PageAsync(first: 1, around: newer.Id),
            hasNext: true,
            hasPrevious: false,
            newer.Id
        );
        AssertPage(
            await PageAsync(first: 1, around: other.Id),
            hasNext: true,
            hasPrevious: false,
            newer.Id
        );
        // The arrival filter can exclude both exact hearings; the longer alias then qualifies.
        AssertPage(
            await PageAsync(first: 1, arrivedTo: "1970-01-01T00:00:02Z"),
            hasNext: false,
            hasPrevious: false,
            other.Id
        );
        var wrongScope = await PostGraphqlQueryAsync(
            client,
            query,
            new
            {
                first = 1,
                after = Cursor(head, "endCursor"),
                search = new { term = "000000000" },
                filter = SearchFilter(null),
            },
            token
        );
        Assert.Equal(
            "INVALID_CURSOR",
            wrongScope
                .GetProperty("errors")[0]
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );

        async Task<JsonElement> PageAsync(
            int? first = null,
            int? last = null,
            string? after = null,
            string? before = null,
            Guid? around = null,
            string? arrivedTo = null
        )
        {
            var result = await PostGraphqlQueryAsync(
                client,
                query,
                new
                {
                    first,
                    last,
                    after,
                    before,
                    around,
                    search = new { term = "0000000000" },
                    filter = SearchFilter(arrivedTo),
                },
                token
            );
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            return result.GetProperty("data").GetProperty("meshPacketReceptions");
        }

        object SearchFilter(string? arrivedTo) =>
            new
            {
                regionCodes = new[] { "TST" },
                observerIds = new[] { observer.Id },
                packetTypes = new[] { "ADVERT" },
                arrivedTo,
            };

        static string Cursor(JsonElement page, string key) =>
            page.GetProperty("pageInfo").GetProperty(key).GetString()!;

        static void AssertPage(JsonElement page, bool hasNext, bool hasPrevious, params Guid[] ids)
        {
            Assert.Equal(
                ids,
                page.GetProperty("edges")
                    .EnumerateArray()
                    .Select(edge => edge.GetProperty("node").GetProperty("id").GetGuid())
            );
            var info = page.GetProperty("pageInfo");
            Assert.Equal(hasNext, info.GetProperty("hasNextPage").GetBoolean());
            Assert.Equal(hasPrevious, info.GetProperty("hasPreviousPage").GetBoolean());
        }

        async Task<Guid[]> Find(string term, Position? position = null, int? from = null) =>
            (
                await reads.ReadReceptionsAsync(
                    new(
                        [],
                        [],
                        [],
                        from is { } time ? Instant.FromUnixTimeSeconds(time) : null,
                        null
                    )
                    {
                        Search = new(term),
                    },
                    10,
                    position,
                    false,
                    null,
                    token
                )
            )
                .Rows.Select(row => row.Id)
                .ToArray();

        MeshPacketReception Hearing(MeshPacket frame, int secondOfDay, int id)
        {
            var hearing = new MeshPacketReception
            {
                Id = Guid.Parse($"00000000-0000-0000-0000-{id:D12}"),
                Observer = observer,
                Broker = broker,
                Packet = frame,
                RegionCode = "TST",
                ArrivedAt = Instant.FromUnixTimeSeconds(secondOfDay),
            };
            seed.MeshPacketReceptions.Add(hearing);
            return hearing;
        }

        static StoredPacketContent WithKey(
            byte value,
            string prefix,
            bool verified = true,
            string? name = null
        )
        {
            var digest = new byte[32];
            digest[0] = value;
            return new()
            {
                Id = Guid.CreateVersion7(),
                Type = PacketType.Advert,
                Payload = [value],
                PayloadHash = digest,
                VerifiedAdvertKey = $"{prefix}{value:x2}".PadRight(64, '0'),
                VerifiedAdvertName = name,
                SignatureVerification = new()
                {
                    Status = verified
                        ? AdvertSignatureStatus.Verified
                        : AdvertSignatureStatus.InvalidSignature,
                },
            };
        }

        MeshPacket Frame(byte tail, StoredPacketContent? storedContent = null)
        {
            var digest = new byte[32];
            digest[^1] = tail;
            var packet = new MeshPacket
            {
                Id = Guid.CreateVersion7(),
                Content = storedContent ?? content,
                ContentId = (storedContent ?? content).Id,
                Type = PacketType.Advert,
                RouteType = RouteType.Flood,
                PacketHash = digest,
                ShortHash = Base64Url.EncodeToString(digest),
                PayloadHash = (storedContent ?? content).PayloadHash,
                PathPrefixes = ["beef"],
                PathPrefixWidth = 1,
                RawPacket = [tail],
            };
            seed.MeshPackets.Add(packet);
            return packet;
        }
    }

    private class AliasWriteSignal : DbCommandInterceptor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("SET \"DisplayAlias\"", StringComparison.Ordinal))
            {
                Started.TrySetResult();
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
