using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Scopes;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketGroupReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Packet_group_history_pages_large_groups_before_loading_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var start = DateTimeOffset.UnixEpoch.AddYears(55);
        await SeedFloodOverlapQualificationAsync(database, start, token);
        var times = new List<TimeSpan>();
        await using var gateway = BuildTrafficGateway(
            database,
            new TrafficReadInterceptor(measure: times.Add)
        );
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string query = """
            query ($from: Instant!) {
              meshPacketGroups(first:32, filter:{arrivedFrom:$from}) {
                edges { node { ... on MeshPacketGroup { id displayAlias summary { pathCount receptionCount possibleRepeatCount } total:summary(scope:FULL) { receptionCount } } } }
              }
            }
            """;
        var from = NodaTime.Text.InstantPattern.ExtendedIso.Format(
            Instant.FromDateTimeOffset(start)
        );
        var watch = Stopwatch.StartNew();
        var result = await PostGraphqlQueryAsync(client, query, new { from }, token);
        output.WriteLine(
            $"Grouped 60k receptions: {times.Count} reads, max SQL {times.Max().TotalMilliseconds:F1} ms, HTTP {watch.Elapsed.TotalMilliseconds:F1} ms"
        );
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        var edges = result.GetProperty("data").GetProperty("meshPacketGroups").GetProperty("edges");
        Assert.Equal(QualificationDays, edges.GetArrayLength());
        Assert.All(edges.EnumerateArray(), edge =>
        {
            var summary = edge.GetProperty("node").GetProperty("summary");
            Assert.Equal(1000, summary.GetProperty("pathCount").GetInt64());
            Assert.Equal(2000, summary.GetProperty("receptionCount").GetInt64());
            Assert.Equal(500, summary.GetProperty("possibleRepeatCount").GetInt64());
        });
        times.Clear();
        watch.Restart();
        var detail = await PostGraphqlQueryAsync(
            client,
            """
            query ($id:ID!) { meshPacketGroupById(id:$id) { ... on MeshPacketGroup {
              evidence { receptions(first:20) { edges { node { id } } pageInfo { hasNextPage } } }
            } } }
            """,
            new { id = edges[0].GetProperty("node").GetProperty("id").GetGuid() },
            token
        );
        output.WriteLine(
            $"Grouped detail: {times.Count} reads, max SQL {times.Max().TotalMilliseconds:F1} ms, HTTP {watch.Elapsed.TotalMilliseconds:F1} ms"
        );
        Assert.False(detail.TryGetProperty("errors", out _), detail.ToString());
        var page = detail
            .GetProperty("data")
            .GetProperty("meshPacketGroupById")
            .GetProperty("evidence")
            .GetProperty("receptions");
        Assert.Equal(20, page.GetProperty("edges").GetArrayLength());
        Assert.True(page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var ids = edges
            .EnumerateArray()
            .Select(e => e.GetProperty("node").GetProperty("id").GetGuid())
            .ToArray();
        var batch = new { ids = ids.Append(ids[0]).Append(Guid.NewGuid()).ToArray() };
        const string summaries = """
            query ($ids:[ID!]!) {
              meshPacketGroupsByIds(ids:$ids) { id summary { receptionCount } }
            }
            """;
        times.Clear();
        var refreshed = await PostGraphqlQueryAsync(client, summaries, batch, token);
        Assert.False(refreshed.TryGetProperty("errors", out _), refreshed.ToString());
        var rows = refreshed.GetProperty("data").GetProperty("meshPacketGroupsByIds");
        Assert.Equal(ids.Length, rows.GetArrayLength());
        Assert.All(rows.EnumerateArray(), row =>
            Assert.Equal(2000, row.GetProperty("summary").GetProperty("receptionCount").GetInt64())
        );
        output.WriteLine($"Batch of {batch.ids.Length} IDs: {times.Count} reads");
        Assert.InRange(times.Count, 1, 13);
        var tooMany = await PostGraphqlQueryAsync(
            client,
            summaries,
            new { ids = Enumerable.Repeat(ids[0], 33) },
            token
        );
        Assert.Equal(
            "INVALID_INPUT",
            tooMany
                .GetProperty("errors")[0]
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );
        var nested = await PostGraphqlQueryAsync(
            client,
            """
            query ($ids:[ID!]!) {
              meshPacketGroupsByIds(ids:$ids) { evidence { paths(first:1) { edges { node { key } } } } }
            }
            """,
            batch,
            token
        );
        Assert.Contains(
            "cost",
            nested.GetProperty("errors")[0].GetProperty("message").GetString()!,
            StringComparison.OrdinalIgnoreCase
        );
    }

    [PgmqFact]
    public async Task Packet_group_codes_extend_only_the_new_owner_and_union_exact_wire_hits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        await using var db = database.CreateDbContext();
        // Reserve the first two prefixes for the synthetic RawCustom 0x33 identity.
        string[] owners = ["G-AD93NX9W", "G-AD93NX9WS"];
        for (var i = 0; i < owners.Length; i++)
        {
            byte[] payload = [(byte)(i + 1)];
            db.PacketContents.Add(
                new StoredPacketContent
                {
                    Id = Guid.CreateVersion7(),
                    Type = PacketType.RawCustom,
                    Payload = payload,
                    PayloadHash = System.Security.Cryptography.SHA256.HashData(payload),
                    DisplayAlias = owners[i],
                }
            );
        }
        await db.SaveChangesAsync(token);
        var raw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [0x33])
        );
        var original = await ReceiveAndProcessAsync(database, observer, raw, at, token);
        await ReceiveAsync(database, observer, raw, Guid.CreateVersion7(), at, token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);
        Assert.Equal(1, await db.MeshPacketReceptions.CountAsync(token));
        var issued = await db
            .MeshPacketReceptions.Select(r => r.Packet!.Content.DisplayAlias)
            .SingleAsync(token);
        Assert.NotNull(issued);
        Assert.Equal("G-AD93NX9WS4", issued);
        Assert.Equal(
            2,
            await db.PacketContents.CountAsync(c => owners.Contains(c.DisplayAlias!), token)
        );

        var other = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [0x34])),
            at.AddSeconds(1),
            token
        );
        // Simulate an existing exact wire code in the overlapping namespace.
        var packet = await db
            .MeshPacketReceptions.Where(r => r.Id == other)
            .Select(r => r.Packet!)
            .SingleAsync(token);
        packet.DisplayAlias = issued[2..];
        await db.SaveChangesAsync(token);
        var reads = new MeshPacketGroupReadManager(database);
        var filter = new ReceptionFilter([], [], [], null, null)
        {
            Search = new(issued[2..].ToLowerInvariant()),
        };
        var both = await reads.ReadHistoryAsync(new(filter, 3), token);
        Assert.Equal(new[] { other, original }, both.Rows.Select(r => r.First.Id));
        var exact = await reads.ReadHistoryAsync(
            new(filter with { Search = new(issued) }, 3),
            token
        );
        Assert.Equal(original, Assert.Single(exact.Rows).First.Id);
    }

    [PgmqFact]
    public async Task Packet_group_path_identity_separates_semantics_width_progress_and_unknowns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow;
        var reads = new MeshPacketGroupReadManager(database);
        var filter = new ReceptionFilter([], [], [], null, null);
        var raw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1], [10, 10])
        );
        var original = await ReceiveAndProcessAsync(database, observer, raw, at, token);
        await ReceiveAndProcessAsync(
            database,
            observer,
            raw,
            at.AddSeconds(2),
            token,
            observerOverride: true
        );
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Direct, PacketType.RawCustom, [1], [10, 10])
            ),
            at.AddSeconds(1),
            token
        );
        var early = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.RawCustom, [1], [10, 10], 2)
            ),
            at.AddSeconds(-10),
            token
        );
        byte[] reserved = [raw[0], 0xc0, 1];
        await ReceiveAndProcessAsync(database, observer, reserved, at.AddSeconds(3), token);
        await ReceiveAndProcessAsync(database, observer, reserved, at.AddSeconds(4), token);
        var group = Assert.Single((await reads.ReadHistoryAsync(new(filter, 2), token)).Rows);
        Assert.Equal(early, group.Matching!.FirstReceptionId);
        Assert.Equal(3, group.Matching.PathCount);
        Assert.Equal(2, group.Matching.UnknownPathReceptionCount);
        Assert.Equal(0, group.Matching.PossibleRepeatCount);
        Assert.Equal(2, group.Matching.ObserverCount);
        Assert.Null(group.Matching.SingleObserver);
        var page = new EvidencePage(group.Position.Id, filter, false, 10, null, null);
        var paths = await reads.ReadPathsAsync(page, token);
        Assert.Equal(4, paths.Length);
        Assert.Equal(2, paths[0].Path!.Width);
        Assert.Equal(PathAssessmentKind.DirectRemainingRoute, paths[1].Path!.Kind);
        Assert.Equal(new[] { "0a", "0a" }, paths[2].Path!.Prefixes);
        Assert.Equal(2, paths[2].ReceptionCount);
        Assert.Null(paths[3].Path);
        Assert.Equal(
            paths[3].Key,
            Assert
                .Single(await reads.ReadPathsAsync(page with { AfterKey = paths[2].Key }, token))
                .Key
        );
        var unknown = await reads.ReadReceptionsAsync(page with { PathKey = paths[3].Key }, token);
        Assert.Equal(2, unknown.Length);
        Assert.All(unknown, r => Assert.Null(r.ObserverPathReceptionCount));
        var cross = await reads.ReadReceptionsAsync(
            page with
            {
                AfterKey = paths[1].Key,
                After = new(
                    Instant.FromDateTimeOffset(at.AddSeconds(1)),
                    Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")
                ),
            },
            token
        );
        Assert.Equal(original, cross[0].Reception.Id);
        foreach (var progress in new byte[][] { [], [1], [2], [3, 4] })
        {
            await ReceiveAndProcessAsync(
                database,
                observer,
                PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Direct, PacketType.Trace, [1], progress)
                ),
                at,
                token
            );
        }
        var traces = Assert.Single(
            (
                await reads.ReadHistoryAsync(
                    new(filter with { PacketTypes = [PacketType.Trace] }, 2),
                    token
                )
            ).Rows
        );
        Assert.NotEqual(group.Position.Id, traces.Position.Id);
        var stages = await reads.ReadPathsAsync(page with { GroupId = traces.Position.Id }, token);
        Assert.Equal(new int?[] { 0, 1, 2 }, stages.Select(p => p.Path!.ProgressLength));
        Assert.All(stages, p => Assert.Null(p.Path!.Prefixes));
        Assert.Equal(2, stages[1].ReceptionCount);
        Assert.Equal(1, stages[1].PossibleRepeatCount);
    }

    [PgmqFact]
    public async Task Packet_groups_preserve_paths_and_filter_before_aggregation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var observer = AdvertSigningKey.Generate();
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        var ids = new List<Guid>();
        foreach (
            var (prefixes, count) in new (byte[], int)[]
            {
                ([10, 11, 13], 4),
                ([10, 12, 13], 3),
                ([10, 11], 2),
                ([], 2),
            }
        )
        {
            var raw = PacketCodec.Encode(
                PacketCodec.Create(
                    RouteType.TransportFlood,
                    PacketType.RawCustom,
                    [1, 2],
                    prefixes,
                    transportCodes: [0xBE, 0xEF, 0x12, 0x34]
                )
            );
            for (var i = 0; i < count; i++)
            {
                ids.Add(
                    await ReceiveAndProcessAsync(
                        database,
                        observer,
                        raw,
                        at.AddSeconds(ids.Count),
                        token
                    )
                );
            }
        }
        var reads = new MeshPacketGroupReadManager(database);
        var filter = new ReceptionFilter([], [], [], null, null);
        var row = Assert.Single((await reads.ReadHistoryAsync(new(filter, 2), token)).Rows);
        var id = row.Position.Id;
        Assert.Equal(11, row.Matching!.ReceptionCount);
        Assert.Equal(4, row.Matching.PathCount);
        Assert.Equal(7, row.Matching.PossibleRepeatCount);
        var page = new EvidencePage(id, filter, false, 20, null, null);
        var paths = await reads.ReadPathsAsync(page, token);
        Assert.Equal(new long[] { 2, 2, 4, 3 }, paths.Select(p => p.ReceptionCount));
        Assert.Equal(
            6,
            paths.Where(p => p.Path!.Prefixes is ["0a", "0b", ..]).Sum(p => p.ReceptionCount)
        );
        Assert.Equal(11, Assert.Single(await reads.ReadRegionsAsync(page, token)).ReceptionCount);
        Assert.Equal(
            7,
            Assert.Single(await reads.ReadObserversAsync(page, token)).PossibleRepeatCount
        );
        var evidence = await reads.ReadReceptionsAsync(page, token);
        Assert.Equal(ids.Order(), evidence.Select(e => e.Reception.Id).Order());
        Assert.Equal(7, evidence.Count(e => e.PossibleRepeat));
        var from = Instant.FromDateTimeOffset(at.AddSeconds(-1));
        var histogram = await reads.ReadHistogramAsync(
            filter,
            from,
            from + Duration.FromMinutes(1),
            900,
            token
        );
        Assert.Equal(1, Assert.Single(histogram).Count);
        var searched = filter with
        {
            Search = new(row.DisplayAlias![2..]),
            ArrivedTo = Instant.FromDateTimeOffset(at.AddSeconds(6.5)),
        };
        var found = Assert.Single((await reads.ReadHistoryAsync(new(searched, 2), token)).Rows);
        Assert.Equal(7, found.Matching!.ReceptionCount);
        Assert.Equal(2, found.Matching.PathCount);
        Assert.Equal(11, found.Full!.ReceptionCount);
        var wire = row.First.Details!.Packet!;
        var byWire = filter with { Search = new(wire.DisplayAlias!) };
        var hit = Assert.Single((await reads.ReadHistoryAsync(new(byWire, 2), token)).Rows);
        Assert.Equal(4, hit.Matching!.ReceptionCount);
        Assert.Equal(3, hit.Matching.PossibleRepeatCount);
        var highlighted = await reads.ReadReceptionsAsync(
            page with
            {
                Filter = byWire,
                Full = true,
            },
            token
        );
        Assert.Equal(4, highlighted.Count(e => e.MatchesSelection && e.MatchesWire));
        Assert.Equal(7, highlighted.Count(e => !e.MatchesSelection && !e.MatchesWire));
        var noMatch = byWire with { ArrivedFrom = Instant.FromDateTimeOffset(at.AddSeconds(5)) };
        Assert.Empty((await reads.ReadHistoryAsync(new(noMatch, 2), token)).Rows);
        var variant = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Direct, PacketType.RawCustom, [1, 3])
        );
        var single = await ReceiveAndProcessAsync(
            database,
            observer,
            variant,
            at.AddSeconds(15),
            token
        );
        var standalone = Guid.CreateVersion7();
        await ReceiveAsync(database, observer, [1], standalone, at.AddSeconds(15), token);
        await ProcessLiveWorkAsync(database, database.Options.IngestionQueue, token);

        await using (var db = database.CreateDbContext())
        {
            var firstPacket = await db
                .MeshPacketReceptions.Where(r => r.Id == ids[0])
                .Select(r => r.Packet!)
                .SingleAsync(token);
            firstPacket.Scope = new TransportScope { Id = Guid.CreateVersion7(), Name = "#lt" };
            firstPacket.ScopeResolutionStatus = ScopeResolutionStatus.Matched;
            await db.SaveChangesAsync(token);
        }

        var commands = new TrafficReadInterceptor();
        await using var gateway = BuildTrafficGateway(database, commands);
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string history = """
            query ($after: Cursor, $before: Cursor, $first: Int, $last: Int, $around: ID, $search: MeshPacketSearchInput) {
              meshPacketGroups(first:$first,after:$after,last:$last,before:$before,aroundReceptionId:$around,search:$search) {
                edges { cursor node { __typename ... on MeshPacketReception { id sharedPayloadId }
                  ... on MeshPacketGroup { id displayAlias scopeName unresolvedScopeCode summary { receptionCount pathCount firstReceptionId routeTypes firstRegionCodes } }
                } }
                pageInfo { hasPreviousPage hasNextPage }
              }
            }
            """;
        var first = (await Read(history, new { first = 1 })).GetProperty("meshPacketGroups");
        var edge = first.GetProperty("edges")[0];
        Assert.Equal(standalone, edge.GetProperty("node").GetProperty("id").GetGuid());
        Assert.Equal(
            JsonValueKind.Null,
            edge.GetProperty("node").GetProperty("sharedPayloadId").ValueKind
        );
        var next = (
            await Read(history, new { first = 2, after = edge.GetProperty("cursor").GetString() })
        )
            .GetProperty("meshPacketGroups")
            .GetProperty("edges");
        Assert.Equal(
            single,
            next[0]
                .GetProperty("node")
                .GetProperty("summary")
                .GetProperty("firstReceptionId")
                .GetGuid()
        );
        Assert.Equal(id, next[1].GetProperty("node").GetProperty("id").GetGuid());
        Assert.Equal("#lt", next[1].GetProperty("node").GetProperty("scopeName").GetString());
        Assert.Null(next[1].GetProperty("node").GetProperty("unresolvedScopeCode").GetString());
        Assert.Null(next[0].GetProperty("node").GetProperty("scopeName").GetString());
        Assert.Null(next[0].GetProperty("node").GetProperty("unresolvedScopeCode").GetString());
        var later = (
            await Read(
                """
                query ($id: ID!, $from: Instant!) {
                  meshPacketGroupById(id:$id,filter:{arrivedFrom:$from}) {
                    ... on MeshPacketGroup { scopeName unresolvedScopeCode }
                  }
                }
                """,
                new
                {
                    id,
                    from = NodaTime.Text.InstantPattern.ExtendedIso.Format(
                        from + Duration.FromSeconds(5)
                    ),
                }
            )
        ).GetProperty("meshPacketGroupById");
        Assert.Null(later.GetProperty("scopeName").GetString());
        Assert.Equal("BEEF", later.GetProperty("unresolvedScopeCode").GetString());
        var previous = (
            await Read(
                history,
                new { last = 1, before = next[0].GetProperty("cursor").GetString() }
            )
        ).GetProperty("meshPacketGroups");
        Assert.Equal(
            standalone,
            previous.GetProperty("edges")[0].GetProperty("node").GetProperty("id").GetGuid()
        );
        var around = (await Read(history, new { first = 1, around = ids[7] })).GetProperty(
            "meshPacketGroups"
        );
        Assert.Equal(
            id,
            around.GetProperty("edges")[0].GetProperty("node").GetProperty("id").GetGuid()
        );
        Assert.True(around.GetProperty("pageInfo").GetProperty("hasPreviousPage").GetBoolean());
        var lookup = (
            await Read(
                history,
                new { first = 1, search = new { term = row.DisplayAlias!.ToLowerInvariant() } }
            )
        ).GetProperty("meshPacketGroups");
        Assert.Equal(
            id,
            lookup.GetProperty("edges")[0].GetProperty("node").GetProperty("id").GetGuid()
        );
        const string overview = """
            query ($id: ID!, $term: String!, $after: Cursor, $path: ID) {
              meshPacketGroupById(id:$id,search:{term:$term}) { ... on MeshPacketGroup {
                id displayAlias summary { receptionCount possibleRepeatCount } total:summary(scope:FULL) { receptionCount }
                evidence(scope:FULL) {
                  paths(first:5) { edges { node { key path { kind prefixes } receptionCount } } }
                  receptions(first:1,after:$after,pathKey:$path) { edges { cursor matchesWire matchesSelection possibleRepeat observerPathReceptionCount node { id sharedPayloadId rssi snr } } }
                  observers(first:1) { edges { node { id } receptionCount } }
                  regions(first:1) { edges { node { code } firstReceptionId receptionCount } }
                }
              } }
            }
            """;
        var term = Convert.ToHexString(wire.PacketHash);
        var path = paths[2].Key;
        var detail = (
            await Read(
                overview,
                new
                {
                    id,
                    term,
                    path,
                }
            )
        ).GetProperty("meshPacketGroupById");
        Assert.Equal(4, detail.GetProperty("summary").GetProperty("receptionCount").GetInt64());
        Assert.Equal(11, detail.GetProperty("total").GetProperty("receptionCount").GetInt64());
        var item = detail.GetProperty("evidence").GetProperty("receptions").GetProperty("edges")[0];
        Assert.True(item.GetProperty("matchesWire").GetBoolean());
        Assert.False(item.GetProperty("possibleRepeat").GetBoolean());
        var after = item.GetProperty("cursor").GetString();
        var continued = (
            await Read(
                overview,
                new
                {
                    id,
                    term,
                    path,
                    after,
                }
            )
        ).GetProperty("meshPacketGroupById").GetProperty("evidence").GetProperty("receptions").GetProperty("edges")[0];
        Assert.Equal(ids[1], continued.GetProperty("node").GetProperty("id").GetGuid());
        Assert.True(continued.GetProperty("possibleRepeat").GetBoolean());
        Assert.Equal(4, continued.GetProperty("observerPathReceptionCount").GetInt64());
        const string locate = """
            query ($id:ID!, $term:String!, $key:ID!, $rx:ID!, $after:Cursor) {
              meshPacketGroupById(id:$id, search:{term:$term}) { ... on MeshPacketGroup {
                evidence {
                  paths(first:1,key:$key,after:$after) { edges { node { key } } }
                  receptions(first:1,receptionId:$rx,after:$after) { edges { pathKey } }
                }
                all:evidence(scope:FULL) {
                  paths(first:1,key:$key) { edges { node { key } } }
                  receptions(first:1,receptionId:$rx,pathKey:$key) {
                    edges { pathKey possibleRepeat observerPathReceptionCount matchesSelection node { id } }
                  }
                }
              } }
            }
            """;
        var key = paths[3].Key;
        var rx = ids[6];
        const string visible = """
            query ($id:ID!, $term:String!) {
              meshPacketGroupById(id:$id, search:{term:$term}) {
                __typename
                ... on MeshPacketGroup { id all:evidence(scope:FULL) { paths(first:1) { edges { node { key } } } } }
              }
            }
            """;
        var beforeLookup = commands.Count;
        var hidden = (await Read(visible, new { id, term = "G-ZZZZZZZZZZZZZZZZ" })).GetProperty(
            "meshPacketGroupById"
        );
        Assert.Equal("MeshPacketGroupNotFoundError", hidden.GetProperty("__typename").GetString());
        Assert.Equal(1, commands.Count - beforeLookup);
        beforeLookup = commands.Count;
        var matching = (await Read(visible, new { id, term })).GetProperty("meshPacketGroupById");
        Assert.Equal(id, matching.GetProperty("id").GetGuid());
        Assert.Single(
            matching.GetProperty("all").GetProperty("paths").GetProperty("edges").EnumerateArray()
        );
        Assert.InRange(commands.Count - beforeLookup, 2, 4);
        // Exercise the Web documents at their actual page sizes and gateway cost limits.
        var directory = Path.Combine(AppContext.BaseDirectory, "fixtures", "graphql");
        var query =
            await File.ReadAllTextAsync(Path.Combine(directory, "live-receptions.graphql"), token)
            + "\n"
            + await File.ReadAllTextAsync(Path.Combine(directory, "packet-groups.graphql"), token);
        foreach (
            var operationName in new[]
            {
                "PacketGroupHistory",
                "PacketGroupsByIds",
                "PacketGroup",
                "GroupOverview",
                "GroupMapPage",
                "GroupMapAssessments",
                "GroupPaths",
                "GroupReceptions",
                "GroupRegions",
                "GroupObservers",
                "PacketGroupHistogram",
            }
        )
        {
            var variables = new
            {
                id = operationName == "GroupMapAssessments" ? rx : id,
                ids = new[] { id, id, Guid.NewGuid() },
                second = ids[1],
                pair = true,
                filter = new { },
                scope = "FULL",
                window = "ROLLING_DAY",
                reception = rx,
            };
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new
                {
                    query,
                    operationName,
                    variables,
                },
                token
            );
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.False(json.TryGetProperty("errors", out _), $"{operationName}: {json}");
            if (operationName == "PacketGroupsByIds")
            {
                Assert.Single(
                    json.GetProperty("data").GetProperty("meshPacketGroupsByIds").EnumerateArray()
                );
            }
            if (operationName == "GroupReceptions")
            {
                var match = json.GetProperty("data")
                    .GetProperty("meshPacketGroupById")
                    .GetProperty("evidence")
                    .GetProperty("receptions")
                    .GetProperty("edges")[0];
                Assert.Equal(rx, match.GetProperty("node").GetProperty("id").GetGuid());
                Assert.Equal(key, match.GetProperty("pathKey").GetString());
            }
        }
        var located = (
            await Read(
                locate,
                new
                {
                    id,
                    term,
                    key,
                    rx,
                }
            )
        ).GetProperty("meshPacketGroupById");
        foreach (var field in new[] { "paths", "receptions" })
        {
            Assert.Empty(
                located
                    .GetProperty("evidence")
                    .GetProperty(field)
                    .GetProperty("edges")
                    .EnumerateArray()
            );
        }
        var all = located.GetProperty("all");
        Assert.Equal(
            key,
            all.GetProperty("paths")
                .GetProperty("edges")[0]
                .GetProperty("node")
                .GetProperty("key")
                .GetString()
        );
        var selected = Assert.Single(
            all.GetProperty("receptions").GetProperty("edges").EnumerateArray()
        );
        Assert.Equal(rx, selected.GetProperty("node").GetProperty("id").GetGuid());
        Assert.True(selected.GetProperty("possibleRepeat").GetBoolean());
        Assert.False(selected.GetProperty("matchesSelection").GetBoolean());
        Assert.Equal(3, selected.GetProperty("observerPathReceptionCount").GetInt64());
        var invalid = await PostGraphqlQueryAsync(
            client,
            locate,
            new
            {
                id,
                term,
                key,
                rx,
                after,
            },
            token
        );
        Assert.All(invalid.GetProperty("errors").EnumerateArray(), error =>
            Assert.Equal(
                "INVALID_INPUT",
                error.GetProperty("extensions").GetProperty("code").GetString()
            )
        );
        var wrong = await PostGraphqlQueryAsync(
            client,
            overview,
            new
            {
                id,
                term,
                path = paths[0].Key,
                after,
            },
            token
        );
        Assert.Equal(
            "INVALID_CURSOR",
            wrong.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
        );
        var counts = await Read(
            """
            { meshPacketGroupHistogram(window:ROLLING_DAY) { isSnapshot nextRefreshCursor buckets { count } }
              meshPacketReceptionHistogram(window:ROLLING_DAY) { buckets { count } } }
            """,
            new { }
        );
        var grouped = counts.GetProperty("meshPacketGroupHistogram");
        Assert.True(grouped.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(JsonValueKind.Null, grouped.GetProperty("nextRefreshCursor").ValueKind);
        Assert.Equal(
            3,
            grouped
                .GetProperty("buckets")
                .EnumerateArray()
                .Sum(b => b.GetProperty("count").GetInt64())
        );
        Assert.Equal(
            13,
            counts
                .GetProperty("meshPacketReceptionHistogram")
                .GetProperty("buckets")
                .EnumerateArray()
                .Sum(b => b.GetProperty("count").GetInt64())
        );

        async Task<JsonElement> Read(string query, object variables)
        {
            var json = await PostGraphqlQueryAsync(client, query, variables, token);
            Assert.False(json.TryGetProperty("errors", out _), json.ToString());
            return json.GetProperty("data");
        }
    }
}
