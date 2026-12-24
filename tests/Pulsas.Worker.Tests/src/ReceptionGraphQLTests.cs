using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Funcky.Monads;
using HotChocolate.CostAnalysis.Types;
using HotChocolate.Execution;
using HotChocolate.Transport.Formatters;
using HotChocolate.Types;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NodaTime;
using Pulsas.Gateway.ApiService;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.GraphQL;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketPayloadReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;
using WireControlSubtype = Pulsas.MeshCore.Payloads.Control.ControlSubtype;

namespace Pulsas.Worker.Tests;

public class ReceptionGraphQLTests
{
    internal const string TestCursorKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private static readonly Guid ReceptionId = Guid.Parse("9224bdbf-7892-415a-8a25-72beb2f68cbc");
    private static readonly Instant At =
        Instant.FromUtc(2026, 11, 18, 12, 0) + Duration.FromNanoseconds(123);
    private const string Read = """
        query ($id: ID!) {
          meshPacketReceptionById(id: $id) {
            __typename
            ... on MeshPacketReception { id arrivedAt heardAt rssi snr packetId }
            ... on MeshPacketReceptionNotFoundError { message }
          }
        }
        """;
    private const string ReadAssessment = """
        query ReceptionDetail($id: ID!) {
          meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
            id packetId arrivedAt heardAt
            pathAssessment {
              assessedAt policyVersion pathKind status
              hops {
                position prefix outcome
                selectedCandidate { nodeId publicKey confidence reasons supportCount }
                preferredCandidate { publicKey confidence selected supportCount }
                candidates(first: 8) { items { publicKey confidence } totalCount hasMore }
              }
            }
          } }
        }
        """;

    [Theory]
    [InlineData(null, null)]
    [InlineData("55.25", "23.75")]
    [InlineData("0", "0")]
    public async Task Initial_map_center_is_optional_configuration(
        string? latitude,
        string? longitude
    )
    {
        await using var app = BuildMapGateway(latitude, longitude);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            "{ initialMapCenter { latitude longitude } }",
            null,
            CancellationToken.None
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var center = result.RootElement.GetProperty("data").GetProperty("initialMapCenter");
        if (latitude is null)
        {
            Assert.Equal(JsonValueKind.Null, center.ValueKind);
        }
        else
        {
            Assert.Equal(
                double.Parse(latitude, CultureInfo.InvariantCulture),
                center.GetProperty("latitude").GetDouble()
            );
            Assert.NotNull(longitude);
            Assert.Equal(
                double.Parse(longitude, CultureInfo.InvariantCulture),
                center.GetProperty("longitude").GetDouble()
            );
        }
    }

    [Theory]
    [InlineData("55", null)]
    [InlineData(null, "23")]
    [InlineData("91", "23")]
    [InlineData("55", "-181")]
    [InlineData("NaN", "23")]
    [InlineData("55", "Infinity")]
    public void Invalid_initial_map_center_fails_gateway_configuration(
        string? latitude,
        string? longitude
    )
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            BuildMapGateway(latitude, longitude)
        );
        Assert.Contains("Gateway:InitialMapCenter", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Gateway_exposes_the_optional_minimum_advert_prefix(int? minimum)
    {
        await using var app = BuildMapGateway(
            null,
            null,
            minimum?.ToString(CultureInfo.InvariantCulture)
        );
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            "{ minimumAdvertPrefixBytes minimumHopPrefixBytes }",
            null,
            CancellationToken.None
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.Equal(
            minimum,
            result
                .RootElement.GetProperty("data")
                .GetProperty("minimumAdvertPrefixBytes")
                .Deserialize<int?>()
        );
        Assert.Equal(
            2,
            result.RootElement.GetProperty("data").GetProperty("minimumHopPrefixBytes").GetInt32()
        );
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4")]
    [InlineData("invalid")]
    [InlineData("")]
    public void Invalid_hop_prefix_fails_gateway_configuration(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            BuildMapGateway(null, null, hopMinimum: value)
        );
        Assert.Contains("Paths:MinimumHopPrefixBytes", error.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4")]
    [InlineData("invalid")]
    public void Invalid_minimum_advert_prefix_fails_gateway_configuration(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            BuildMapGateway(null, null, value)
        );
        Assert.Contains("Gateway:MinimumAdvertPrefixBytes", error.Message);
    }

    private static WebApplication BuildMapGateway(
        string? latitude,
        string? longitude,
        string? minimum = null,
        string? hopMinimum = null
    ) => GatewayApplication.Build(new() { EnvironmentName = Environments.Development }, builder =>
        {
            builder.Configuration.Sources.Clear();
            var settings = new Dictionary<string, string?>
            {
                ["Gateway:EnableReceptionReads"] = "true",
                ["Gateway:CursorSigningKey"] = TestCursorKey,
                ["ConnectionStrings:pulsas"] = "Host=127.0.0.1;Database=unused",
            };
            if (latitude is not null)
            {
                settings.Add("Gateway:InitialMapCenter:Latitude", latitude);
            }
            if (longitude is not null)
            {
                settings.Add("Gateway:InitialMapCenter:Longitude", longitude);
            }
            if (minimum is not null)
            {
                settings.Add("Gateway:MinimumAdvertPrefixBytes", minimum);
            }
            if (hopMinimum is not null)
            {
                settings.Add("Paths:MinimumHopPrefixBytes", hopMinimum);
            }
            builder.Configuration.AddInMemoryCollection(settings);
        });

    [Theory]
    [InlineData(
        "PacketHistory",
        "{\"filter\":{\"arrivedTo\":\"2026-11-20T14:00:00Z\",\"packetTypes\":[\"CONTROL\"]}}"
    )]
    [InlineData("PacketFilterOptions", "{\"readObservers\":true,\"readRegions\":true}")]
    [InlineData("PacketReceptionOverview", "{\"id\":\"9224bdbf-7892-415a-8a25-72beb2f68cbc\"}")]
    [InlineData(
        "PacketPathCandidates",
        "{\"id\":\"9224bdbf-7892-415a-8a25-72beb2f68cbc\",\"candidateOffset\":8,\"candidateCount\":8}"
    )]
    public async Task Packet_page_operations_execute_against_the_gateway_contract(
        string operation,
        string variables
    )
    {
        var row = ControlReception(null);
        var packet = row.Details!.Packet! with { ContentId = ReceptionId };
        var reads = new ReceptionReads { Details = row.Details with { Packet = packet } };
        var browser = new HistogramReads { Receptions = [row], Observers = [] };
        await using var app = Build(Environments.Development, true, reads, browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var query = await ReadPacketOperationsAsync(CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            variables,
            operation
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
    }

    [Fact]
    public async Task Packet_history_returns_stored_type_matches_with_pending_payload_projection()
    {
        var row = ControlReception(null, pending: true);
        var browser = new HistogramReads { Receptions = [row] };
        await using var app = Build(Environments.Development, true, browser: browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            await ReadPacketOperationsAsync(CancellationToken.None),
            null,
            CancellationToken.None,
            "{\"filter\":{\"packetTypes\":[\"CONTROL\"]}}",
            "PacketHistory"
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.Equal(
            PacketType.Control,
            Assert.Single(Assert.IsType<ReceptionFilter>(browser.ReceptionFilter).PacketTypes)
        );
        var edge = Assert.Single(
            result
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptions")
                .GetProperty("edges")
                .EnumerateArray()
        );
        var reception = edge.GetProperty("node");
        Assert.Equal(row.Id, reception.GetProperty("id").GetGuid());
        Assert.Equal(
            JsonValueKind.Null,
            reception.GetProperty("packet").GetProperty("payload").ValueKind
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-base64!")]
    [InlineData("AQID")]
    public void Enabled_gateway_requires_a_cursor_signing_key(string? key)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Build(Environments.Development, true, browser: new(), cursorKey: key)
        );
        Assert.Contains("Gateway:CursorSigningKey", error.Message);
    }

    [Fact]
    public async Task Reception_cursor_survives_gateway_restart_only_with_the_same_key()
    {
        var first = ControlReception(null);
        var second = first with { Id = Guid.NewGuid() };
        var browser = new HistogramReads { Receptions = [first, second] };
        const string query = """
            query ($after: Cursor) {
              meshPacketReceptions(first: 1, after: $after) { edges { cursor node { id } } }
            }
            """;
        async Task<JsonDocument> Page(string key, string? after)
        {
            await using var app = Build(
                Environments.Development,
                true,
                browser: browser,
                cursorKey: key
            );
            var executor = await GetExecutorAsync(app, CancellationToken.None);
            return await ExecuteAsync(
                executor,
                query,
                null,
                CancellationToken.None,
                JsonSerializer.Serialize(new { after })
            );
        }

        static JsonElement Edge(JsonDocument page)
        {
            Assert.False(
                page.RootElement.TryGetProperty("errors", out _),
                page.RootElement.ToString()
            );
            return page
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptions")
                .GetProperty("edges")[0];
        }

        using var start = await Page(TestCursorKey, null);
        var cursor = Edge(start).GetProperty("cursor").GetString();
        using var next = await Page(TestCursorKey, cursor);
        Assert.Equal(second.Id, Edge(next).GetProperty("node").GetProperty("id").GetGuid());

        var otherKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        using var rejected = await Page(otherKey, cursor);
        Assert.Equal("INVALID_CURSOR", ErrorCode(rejected));
    }

    [Fact]
    public async Task Packet_history_seeks_exact_reception_and_continues_in_connection_order()
    {
        var rows = Enumerable
            .Range(1, 7)
            .Reverse()
            .Select(index =>
                ControlReception(null, pending: true) with
                {
                    Id = new Guid(index, 0, 0, new byte[8]),
                }
            )
            .ToImmutableArray();
        var browser = new HistogramReads { Receptions = rows };
        await using var app = Build(Environments.Development, true, browser: browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string fields =
            "edges { cursor node { id } } pageInfo { startCursor endCursor hasNextPage hasPreviousPage }";

        async Task<(string? Start, string? End)> Check(
            string arguments,
            bool previous,
            bool next,
            params int[] indexes
        )
        {
            using var result = await ExecuteAsync(
                executor,
                $"{{ meshPacketReceptions({arguments}) {{ {fields} }} }}",
                null,
                CancellationToken.None
            );
            Assert.False(
                result.RootElement.TryGetProperty("errors", out _),
                result.RootElement.ToString()
            );
            var connection = result
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptions");
            var edges = connection.GetProperty("edges").EnumerateArray().ToArray();
            Assert.Equal(
                indexes.Select(i => rows[i].Id),
                edges.Select(edge => edge.GetProperty("node").GetProperty("id").GetGuid())
            );
            var info = connection.GetProperty("pageInfo");
            Assert.Equal(previous, info.GetProperty("hasPreviousPage").GetBoolean());
            Assert.Equal(next, info.GetProperty("hasNextPage").GetBoolean());
            var start = info.GetProperty("startCursor").GetString();
            var end = info.GetProperty("endCursor").GetString();
            Assert.Equal(
                edges.Length == 0 ? null : edges[0].GetProperty("cursor").GetString(),
                start
            );
            Assert.Equal(
                edges.Length == 0 ? null : edges[^1].GetProperty("cursor").GetString(),
                end
            );
            return (start, end);
        }

        var anchor = $"aroundReceptionId: \"{rows[3].Id}\"";
        var (start, end) = await Check($"first: 2, {anchor}", true, true, 3, 4);
        var (newer, _) = await Check($"last: 2, before: \"{start}\"", true, true, 1, 2);
        var (newest, _) = await Check($"last: 2, before: \"{newer}\"", false, true, 0);
        var (_, oldest) = await Check($"first: 4, after: \"{end}\"", false, false, 5, 6);
        await Check($"first: 2, after: \"{oldest}\"", false, false);
        await Check($"last: 2, before: \"{newest}\"", false, false);
        await Check($"first: 2, aroundReceptionId: \"{Guid.Empty}\"", false, true, 0, 1);
        var (_, latestEnd) = await Check("first: 2", false, true, 0, 1);
        await Check($"first: 2, after: \"{latestEnd}\"", false, true, 2, 3);

        foreach (
            var invalid in new[]
            {
                anchor,
                $"first: 2, {anchor}, after: \"{end}\"",
                $"last: 2, {anchor}",
                $"first: 2, {anchor}, before: \"{start}\"",
            }
        )
        {
            using var rejected = await ExecuteAsync(
                executor,
                $"{{ meshPacketReceptions({invalid}) {{ {fields} }} }}",
                null,
                CancellationToken.None
            );
            Assert.Equal("INVALID_INPUT", ErrorCode(rejected));
        }
        using var wrongFilter = await ExecuteAsync(
            executor,
            $"{{ meshPacketReceptions(last: 2, before: \"{start}\", filter: {{ packetTypes: [CONTROL] }}) {{ {fields} }} }}",
            null,
            CancellationToken.None
        );
        Assert.Equal("INVALID_CURSOR", ErrorCode(wrongFilter));
    }

    [Fact]
    public async Task Packet_page_subscription_yields_the_gateway_reception_projection()
    {
        var row = ControlReception(null);
        await using var app = Build(
            Environments.Development,
            true,
            reads: new ReceptionReads(),
            groups: new PayloadReads(),
            live: new PacketLiveReads(row)
        );
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var request = OperationRequestBuilder
            .New()
            .SetDocument(await ReadPacketOperationsAsync(CancellationToken.None))
            .SetOperationName("LivePacketReceptions")
            .SetFlags(RequestFlags.AllowSubscription)
            .Build();
        await using var result = await executor.ExecuteAsync(request, CancellationToken.None);
        var stream = Assert.IsAssignableFrom<IResponseStream>(result);
        await using var events = stream.ReadResultsAsync().GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        using var payload = FormatResult(events.Current);
        Assert.False(
            payload.RootElement.TryGetProperty("errors", out _),
            payload.RootElement.ToString()
        );
        var reception = payload
            .RootElement.GetProperty("data")
            .GetProperty("meshPacketReceptionProcessed");
        Assert.Equal(row.Id, reception.GetProperty("id").GetGuid());
        Assert.Equal("short", reception.GetProperty("packet").GetProperty("shortHash").GetString());
        Assert.False(await events.MoveNextAsync());
    }

    [Fact]
    public async Task Observer_subscription_yields_the_mesh_observer_presence_projection()
    {
        var now = Instant.FromUtc(2026, 12, 21, 12, 0);
        var at = now - Duration.FromSeconds(10);
        var observer = new ObserverRow(
            Guid.NewGuid(),
            [.. Enumerable.Range(1, 32).Select(value => (byte)value)],
            "Observer",
            at,
            at,
            at,
            at,
            "TST"
        );
        await using var app = Build(
            Environments.Development,
            true,
            live: new ObserverLiveReads(observer),
            clock: new HistogramClock { Now = now }
        );
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var request = OperationRequestBuilder
            .New()
            .SetDocument(
                "subscription { meshObserverChanged { id publicKey name regionCode status lastStatusAt uptimeSeconds } }"
            )
            .SetFlags(RequestFlags.AllowSubscription)
            .Build();
        await using var result = await executor.ExecuteAsync(request, CancellationToken.None);
        var stream = Assert.IsAssignableFrom<IResponseStream>(result);
        await using var events = stream.ReadResultsAsync().GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        using var payload = FormatResult(events.Current);
        Assert.False(
            payload.RootElement.TryGetProperty("errors", out _),
            payload.RootElement.ToString()
        );
        var changed = payload.RootElement.GetProperty("data").GetProperty("meshObserverChanged");
        Assert.Equal(observer.Id, changed.GetProperty("id").GetGuid());
        Assert.Equal(
            Convert.ToHexStringLower(observer.PublicKey),
            changed.GetProperty("publicKey").GetString()
        );
        Assert.Equal("Observer", changed.GetProperty("name").GetString());
        Assert.Equal("TST", changed.GetProperty("regionCode").GetString());
        Assert.Equal("ONLINE", changed.GetProperty("status").GetString());
        Assert.Equal(
            at.ToUnixTimeMilliseconds(),
            changed.GetProperty("lastStatusAt").GetDateTimeOffset().ToUnixTimeMilliseconds()
        );
        Assert.Equal(10, changed.GetProperty("uptimeSeconds").GetInt64());
        Assert.False(await events.MoveNextAsync());
    }

    private static async Task<string> ReadPacketOperationsAsync(CancellationToken cancellationToken)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "fixtures", "graphql");
        var live = await File.ReadAllTextAsync(
            Path.Combine(directory, "live-receptions.graphql"),
            cancellationToken
        );
        var packets = await File.ReadAllTextAsync(
            Path.Combine(directory, "packet-receptions.graphql"),
            cancellationToken
        );
        var groups = await File.ReadAllTextAsync(
            Path.Combine(directory, "packet-groups.graphql"),
            cancellationToken
        );
        return live + "\n" + packets + "\n" + groups;
    }

    [Theory]
    [InlineData("Production", true)]
    [InlineData("Development", false)]
    public async Task GraphQL_is_not_registered_unless_explicitly_enabled_in_development(
        string environment,
        bool enable
    )
    {
        await using var app = Build(environment, enable, cursorKey: null);
        Assert.Null(app.Services.GetService<IRequestExecutorProvider>());
        Assert.DoesNotContain(
            ((IEndpointRouteBuilder)app)
                .DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>(),
            endpoint =>
                endpoint
                    .RoutePattern.RawText?.TrimStart('/')
                    .StartsWith("graphql", StringComparison.OrdinalIgnoreCase) == true
        );
    }

    [Fact]
    public async Task Required_id_and_scalar_contract_distinguishes_unknown_and_invalid_ids()
    {
        var reads = new ReceptionReads();
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var schema = executor.Schema.ToString();
        Assert.DoesNotContain("serviceInfo", schema);
        Assert.DoesNotContain("type ServiceInfo", schema);
        Assert.Contains("arrivedAt: Instant!", schema);
        Assert.Contains("heardAt: Instant", schema);
        Assert.Contains("regionCodes: [String!]", schema);
        Assert.Contains("code: String!", schema);
        Assert.DoesNotContain("IATA", schema);
        Assert.DoesNotContain("sourceReceptionId", schema);
        Assert.DoesNotContain("fromKey", schema);
        foreach (
            var name in new[]
            {
                "MeshPacketResult",
                "MeshPacketDecodeError",
                "MeshPacketType",
                "MeshPacketPathHop",
                "MeshPacketPathPrefixWidth",
                "MeshNodeRole",
                "MeshObserver",
                "MeshObserverConnection",
                "MeshObserverEdge",
                "MeshObserverFilterInput",
            }
        )
        {
            Assert.Contains(executor.Schema.Types, type => type.Name == name);
        }
        foreach (
            var name in new[]
            {
                "PacketResult",
                "PacketDecodeError",
                "PacketType",
                "PacketPathHop",
                "PathPrefixWidth",
                "NodeRole",
                "Observer",
                "ObserverConnection",
                "ObserverEdge",
                "ObserverFilterInput",
            }
        )
        {
            Assert.DoesNotContain(executor.Schema.Types, type => type.Name == name);
        }

        using var present = await ExecuteAsync(
            executor,
            Read,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        var reception = Reception(present);
        Assert.Equal(ReceptionId, reception.GetProperty("id").GetGuid());
        Assert.Equal(
            "2026-11-18T12:00:00.000000123Z",
            reception.GetProperty("arrivedAt").GetString()
        );
        Assert.Equal(JsonValueKind.Null, reception.GetProperty("heardAt").ValueKind);
        Assert.Equal(-85, reception.GetProperty("rssi").GetInt32());
        Assert.Equal(4.25, reception.GetProperty("snr").GetDouble());
        Assert.Equal(0, reads.AssessmentReads);

        using var unknown = await ExecuteAsync(
            executor,
            Read,
            Guid.Empty.ToString(),
            CancellationToken.None
        );
        Assert.Equal(
            "MeshPacketReceptionNotFoundError",
            Reception(unknown).GetProperty("__typename").GetString()
        );
        using var omitted = await ExecuteAsync(
            executor,
            "{ meshPacketReceptionById { __typename } }",
            null,
            CancellationToken.None
        );
        Assert.True(omitted.RootElement.TryGetProperty("errors", out _));
        using var malformed = await ExecuteAsync(executor, Read, "bad", CancellationToken.None);
        Assert.Equal("INVALID_INPUT", ErrorCode(malformed));
        Assert.Equal(2, reads.ReceivedLookups);
    }

    [Theory]
    [InlineData(
        "meshPacketReceptionById",
        "id",
        "MeshPacketReceptionByIdResult",
        "MeshPacketReception",
        "MeshPacketReceptionNotFoundError",
        10
    )]
    [InlineData(
        "meshPacketPayloadById",
        "id",
        "MeshPacketPayloadByIdResult",
        "MeshPacketPayload",
        "MeshPacketPayloadNotFoundError",
        9001
    )]
    [InlineData(
        "meshPacketById",
        "id",
        "MeshPacketByIdResult",
        "MeshPacket",
        "MeshPacketNotFoundError",
        9001
    )]
    [InlineData(
        "observerActivitySummary",
        "observerId",
        "MeshObserverActivitySummaryResult",
        "MeshObserverActivitySummary",
        "MeshObserverNotFoundError",
        12001
    )]
    public async Task Lookup_schema_requires_an_id_and_preserves_nullable_result_and_cost(
        string field,
        string argument,
        string result,
        string success,
        string miss,
        int cost
    )
    {
        await using var app = Build(Environments.Development, true, new ReceptionReads());
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var lookup = executor.Schema.QueryType.Fields[field];
        Assert.Equal("ID!", lookup.Arguments[argument].Type.ToString());
        var union = Assert.IsAssignableFrom<UnionType>(lookup.Type);
        Assert.Equal(result, union.Name);
        Assert.Equal(
            new[] { success, miss }.Order(),
            union.Types.Select(type => type.Name).Order()
        );
        var directive = lookup.Directives.FirstOrDefault<CostDirective>();
        Assert.NotNull(directive);
        Assert.Equal(cost, directive.ToValue<CostDirective>().Weight);
        Assert.DoesNotContain(
            executor.Schema.Types.GetType<ObjectType>("MeshPacketPayload").Fields,
            field => field.Name == "packet"
        );
    }

    [Fact]
    public async Task Flood_overlap_schema_requires_a_pair_and_preserves_nullable_result_and_cost()
    {
        await using var app = Build(Environments.Development, true, new ReceptionReads());
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var field = executor.Schema.QueryType.Fields["observerFloodOverlap"];
        Assert.Equal("ID!", field.Arguments["observerAId"].Type.ToString());
        Assert.Equal("ID!", field.Arguments["observerBId"].Type.ToString());
        Assert.Equal("Instant!", field.Arguments["from"].Type.ToString());
        Assert.Equal("Instant!", field.Arguments["to"].Type.ToString());
        var filter = Assert.IsAssignableFrom<InputObjectType>(field.Arguments["filter"].Type);
        Assert.Equal("MeshObserverActivityFilterInput", filter.Name);
        var union = Assert.IsAssignableFrom<UnionType>(field.Type);
        Assert.Equal("MeshObserverFloodOverlapResult", union.Name);
        Assert.Equal(
            new[] { "MeshObserverFloodOverlap", "MeshObserverFloodOverlapNotFoundError" },
            union.Types.Select(type => type.Name).Order()
        );
        var miss = executor.Schema.Types.GetType<ObjectType>(
            "MeshObserverFloodOverlapNotFoundError"
        );
        Assert.Equal("[ID!]!", miss.Fields["missingObserverIds"].Type.ToString());
        var cost = field.Directives.FirstOrDefault<CostDirective>();
        Assert.NotNull(cost);
        Assert.Equal(12_001, cost.ToValue<CostDirective>().Weight);
    }

    [Fact]
    public async Task Invalid_lookup_and_reader_failure_do_not_erase_sibling_data()
    {
        var reads = new ReceptionReads { Fail = true };
        var groups = new PayloadReads();
        await using var app = Build(Environments.Development, true, reads, groups: groups);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              malformed: meshPacketById(id: "bad") { __typename }
              unavailable: meshPacketReceptionById(id: $id) { __typename }
              sibling: meshPacketPayloadById(id: $id) { __typename }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        var root = result.RootElement;
        var errors = root.GetProperty("errors")
            .EnumerateArray()
            .ToDictionary(error => error.GetProperty("path")[0].GetString()!);
        Assert.Equal(2, errors.Count);
        Assert.Equal(
            "INVALID_INPUT",
            errors["malformed"].GetProperty("extensions").GetProperty("code").GetString()
        );
        Assert.Contains("unavailable", errors.Keys);
        Assert.DoesNotContain("fixture read failure", root.ToString());
        var data = root.GetProperty("data");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("malformed").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("unavailable").ValueKind);
        Assert.Equal(
            "MeshPacketPayloadNotFoundError",
            data.GetProperty("sibling").GetProperty("__typename").GetString()
        );
    }

    [Theory]
    [InlineData(0, "NONE")]
    [InlineData(3, "ROOM_SERVER")]
    [InlineData(5, "RESERVED5")]
    [InlineData(15, "RESERVED15")]
    public async Task Legacy_advert_role_values_are_preserved(byte role, string expected)
    {
        var reads = new ReceptionReads
        {
            Details = new(
                null,
                null,
                null,
                new(
                    Guid.NewGuid(),
                    "short",
                    new byte[32],
                    PacketType.Advert,
                    RouteType.Flood,
                    1,
                    [],
                    0,
                    new(Advert: new(1, null, role)),
                    PacketSignatureStatus.NotChecked,
                    null
                )
            ),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                packet { ... on MeshPacket { payload { ... on AdvertPayload { role } } } }
              } }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        Assert.Equal(
            expected,
            Reception(result)
                .GetProperty("packet")
                .GetProperty("payload")
                .GetProperty("role")
                .GetString()
        );
    }

    [Fact]
    public async Task Region_codes_use_strings_and_preserve_case_and_whitespace()
    {
        const string code = " North-01 ";
        var reads = new HistogramReads { Region = new(Guid.NewGuid(), code, null, "LT") };
        await using var app = Build(Environments.Development, true, browser: reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($codes: [String!]) {
              meshPacketReceptionHistogram(filter: { regionCodes: $codes }) { isSnapshot }
              regions { edges { node { code } } }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            JsonSerializer.Serialize(new { codes = new[] { code } })
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.Equal(code, Assert.Single(reads.LastFilter!.RegionCodes));
        var edges = result
            .RootElement.GetProperty("data")
            .GetProperty("regions")
            .GetProperty("edges");
        Assert.Equal(
            code,
            Assert
                .Single(edges.EnumerateArray())
                .GetProperty("node")
                .GetProperty("code")
                .GetString()
        );

        using var invalid = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            """{ "codes": [""] }"""
        );
        Assert.Equal("INVALID_INPUT", ErrorCode(invalid));
        Assert.Equal(1, reads.Calls);
    }

    [Fact]
    public async Task Bounded_candidates_do_not_hide_selection_and_missing_assessment_is_null()
    {
        var selected = new CandidateSummary(
            Guid.NewGuid(),
            "selected",
            PathCandidateConfidence.Strong,
            true,
            [PathCandidateReason.NeighbourSupport],
            1
        );
        var weak = selected with
        {
            PublicKey = "weak",
            Confidence = PathCandidateConfidence.Weak,
            Selected = false,
            Reasons = [PathCandidateReason.PrefixMatch],
            SupportCount = 0,
        };
        var reads = new ReceptionReads
        {
            Assessment = new(
                At,
                "test-policy",
                new(
                    PathAssessmentKind.FloodHistory,
                    PathAssessmentStatus.Resolved,
                    [
                        new(
                            0,
                            1,
                            "0a",
                            PathHopOutcome.Resolved,
                            [.. Enumerable.Repeat(weak, 8), selected]
                        ),
                    ]
                )
            ),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                pathAssessment {
                  assessedAt policyVersion status pathKind
                  hops {
                    position prefix width outcome
                    selectedCandidate { nodeId publicKey confidence selected reasons supportCount }
                    preferredCandidate { nodeId selected }
                    candidates { items { publicKey } totalCount hasMore }
                    next: candidates(first: 1, offset: 8) { items { publicKey } hasMore }
                  }
                }
              } }
            }
            """;
        using var found = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        var assessment = Reception(found).GetProperty("pathAssessment");
        Assert.Equal("test-policy", assessment.GetProperty("policyVersion").GetString());
        Assert.Equal("RESOLVED", assessment.GetProperty("status").GetString());
        var hop = Assert.Single(assessment.GetProperty("hops").EnumerateArray());
        Assert.Equal("0a", hop.GetProperty("prefix").GetString());
        var first = hop.GetProperty("candidates");
        Assert.Equal(9, first.GetProperty("totalCount").GetInt32());
        Assert.Equal(8, first.GetProperty("items").GetArrayLength());
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        var winner = hop.GetProperty("selectedCandidate");
        var preferred = hop.GetProperty("preferredCandidate");
        Assert.Equal(selected.NodeId, preferred.GetProperty("nodeId").GetGuid());
        Assert.True(preferred.GetProperty("selected").GetBoolean());
        Assert.Equal(selected.NodeId, winner.GetProperty("nodeId").GetGuid());
        Assert.Equal("selected", winner.GetProperty("publicKey").GetString());
        Assert.Equal("NEIGHBOUR_SUPPORT", winner.GetProperty("reasons")[0].GetString());
        Assert.Equal(1, winner.GetProperty("supportCount").GetInt32());
        Assert.Equal(
            "selected",
            hop.GetProperty("next").GetProperty("items")[0].GetProperty("publicKey").GetString()
        );

        reads.Assessment = null;
        using var missing = await ExecuteAsync(
            executor,
            ReadAssessment,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        Assert.Equal(
            JsonValueKind.Null,
            Reception(missing).GetProperty("pathAssessment").ValueKind
        );
    }

    [Fact]
    public async Task Preferred_candidate_is_a_deterministic_display_default_for_every_hop()
    {
        static CandidateSummary Candidate(string publicKey, int supportCount) =>
            new(
                Guid.NewGuid(),
                publicKey,
                supportCount == 0 ? PathCandidateConfidence.Weak : PathCandidateConfidence.Strong,
                false,
                [PathCandidateReason.PrefixMatch],
                supportCount
            );

        var reads = new ReceptionReads
        {
            Assessment = new(
                At,
                "test-policy",
                new(
                    PathAssessmentKind.FloodHistory,
                    PathAssessmentStatus.Unresolved,
                    [
                        new(
                            0,
                            1,
                            "0a",
                            PathHopOutcome.Ambiguous,
                            [Candidate("0a01", 1), Candidate("0a03", 2), Candidate("0a02", 2)]
                        ),
                        new(
                            1,
                            1,
                            "1b",
                            PathHopOutcome.Ambiguous,
                            [Candidate("1b02", 0), Candidate("1b01", 0)]
                        ),
                        new(2, 1, "2c", PathHopOutcome.Unknown, []),
                        new(3, 1, "3d", PathHopOutcome.Unresolved, [Candidate("3d01", 0)]),
                    ]
                )
            ),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            ReadAssessment,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        var hops = Reception(result).GetProperty("pathAssessment").GetProperty("hops");
        var strong = hops[0].GetProperty("preferredCandidate");
        Assert.Equal("0a02", strong.GetProperty("publicKey").GetString());
        Assert.Equal(2, strong.GetProperty("supportCount").GetInt32());
        var weak = hops[1].GetProperty("preferredCandidate");
        Assert.Equal("1b01", weak.GetProperty("publicKey").GetString());
        Assert.Equal("WEAK", weak.GetProperty("confidence").GetString());
        Assert.Equal(JsonValueKind.Null, hops[2].GetProperty("preferredCandidate").ValueKind);
        Assert.Equal(
            "3d01",
            hops[3].GetProperty("preferredCandidate").GetProperty("publicKey").GetString()
        );
        foreach (var hop in hops.EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, hop.GetProperty("selectedCandidate").ValueKind);
            var preferred = hop.GetProperty("preferredCandidate");
            if (preferred.ValueKind != JsonValueKind.Null)
            {
                Assert.False(preferred.GetProperty("selected").GetBoolean());
            }
        }
    }

    [Fact]
    public async Task Oversized_snapshot_is_an_error_not_a_missing_assessment()
    {
        var reads = new ReceptionReads
        {
            AssessmentError = new(new ReadPathAssessmentError.SnapshotTooLarge()),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            ReadAssessment,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        Assert.Equal("PATH_ASSESSMENT_TOO_LARGE", ErrorCode(result));
        Assert.Equal(
            ReceptionId,
            result
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptionById")
                .GetProperty("id")
                .GetGuid()
        );
    }

    [Theory]
    [InlineData("candidates(first: 21)")]
    [InlineData("candidates(offset: -1)")]
    public async Task Invalid_candidate_pages_are_rejected(string page)
    {
        var reads = new ReceptionReads
        {
            Assessment = new(
                At,
                "test-policy",
                new(
                    PathAssessmentKind.FloodHistory,
                    PathAssessmentStatus.Unresolved,
                    [new(0, 1, "0a", PathHopOutcome.Unresolved, [])]
                )
            ),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var query =
            "query ($id: ID!) { meshPacketReceptionById(id: $id) { ... on MeshPacketReception { pathAssessment { hops { "
            + page
            + " { totalCount } } } } } }";
        using var result = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        Assert.Equal("INVALID_INPUT", ErrorCode(result));
    }

    [Fact]
    public async Task Assessment_aliases_with_different_selections_share_one_load()
    {
        var reads = new ReceptionReads
        {
            Assessment = new(
                At,
                "test-policy",
                new(PathAssessmentKind.FloodHistory, PathAssessmentStatus.Resolved, [])
            ),
        };
        await using var app = Build(Environments.Development, true, reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                a: pathAssessment { status }
                b: pathAssessment { policyVersion }
              } }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        var reception = Reception(result);
        Assert.Equal("RESOLVED", reception.GetProperty("a").GetProperty("status").GetString());
        Assert.Equal(
            "test-policy",
            reception.GetProperty("b").GetProperty("policyVersion").GetString()
        );
        Assert.Equal(1, reads.AssessmentReads);
    }

    [Theory]
    [InlineData(
        """
            query ($id: ID!) {
              meshPacketReceptionById(id: $id) { ... on MeshPacketReception {
                a: pathAssessment { status }
                b: pathAssessment { status }
                c: pathAssessment { status }
              } }
            }
            """,
        true
    )]
    [InlineData(
        "{ meshPacketReceptions(first: 3) { edges { node { pathAssessment { status } } } } }",
        false
    )]
    public async Task Excessive_assessment_reads_are_rejected_before_database_access(
        string query,
        bool usesId
    )
    {
        var reads = new ReceptionReads();
        var browser = new HistogramReads();
        await using var app = Build(Environments.Development, true, reads, browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(
            executor,
            query,
            usesId ? ReceptionId.ToString() : null,
            CancellationToken.None
        );
        Assert.Equal("HC0047", ErrorCode(result));
        Assert.Equal(0, reads.ReceivedLookups);
        Assert.Equal(0, reads.AssessmentReads);
        Assert.Equal(0, browser.Calls);
    }

    [Fact]
    public async Task Histogram_aliases_beyond_the_legacy_root_limit_are_rejected_before_database_access()
    {
        var reads = new HistogramReads();
        await using var app = Build(Environments.Development, true, browser: reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string fragment =
            "fragment TwoHistograms on Query { a: meshPacketReceptionHistogram { isSnapshot } b: meshPacketReceptionHistogram { isSnapshot } }";
        const string four =
            "...TwoHistograms c: meshPacketReceptionHistogram { isSnapshot } d: meshPacketReceptionHistogram { isSnapshot }";
        using var rejected = await ExecuteAsync(
            executor,
            "{ " + four + " e: meshPacketReceptionHistogram { isSnapshot } } " + fragment,
            null,
            CancellationToken.None
        );
        Assert.Equal("RESOURCE_LIMIT", ErrorCode(rejected));
        Assert.Equal(0, reads.Calls);

        using var accepted = await ExecuteAsync(
            executor,
            "{ " + four + " } " + fragment,
            null,
            CancellationToken.None
        );
        Assert.False(
            accepted.RootElement.TryGetProperty("errors", out _),
            accepted.RootElement.ToString()
        );
        Assert.Equal(4, reads.Calls);
    }

    [Fact]
    public async Task Packets_rolling_histogram_replaces_the_previous_open_bucket_by_key()
    {
        var clock = new HistogramClock { Now = Instant.FromUtc(2026, 11, 18, 12, 0) };
        var initial = clock.Now;
        var reads = new HistogramReads();
        await using var app = Build(Environments.Development, true, browser: reads, clock: clock);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($window: MeshPacketReceptionHistogramWindow!, $cursor: Cursor, $filter: MeshPacketReceptionFilterInput!) {
              meshPacketReceptionHistogram(window: $window, refreshCursor: $cursor, filter: $filter) {
                from to sampledAt intervalSeconds isSnapshot nextRefreshCursor
                buckets { from to packetTypes { packetType count } }
              }
            }
            """;

        var snapshot = await Read();
        Assert.True(snapshot.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(96, snapshot.GetProperty("buckets").GetArrayLength());
        Assert.Equal(
            initial - Duration.FromHours(24) + Duration.FromMinutes(15),
            reads.HistogramBounds.From
        );
        Assert.Equal(initial, reads.HistogramBounds.To);
        Assert.Equal(
            initial.ToDateTimeOffset(),
            snapshot.GetProperty("sampledAt").GetDateTimeOffset()
        );
        var cursor = snapshot.GetProperty("nextRefreshCursor").GetString();

        clock.Now += Duration.FromSeconds(30);
        var sameBar = await Read(cursor);
        Assert.False(sameBar.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(cursor, sameBar.GetProperty("nextRefreshCursor").GetString());
        Assert.Single(sameBar.GetProperty("buckets").EnumerateArray());
        Assert.Equal((initial, clock.Now, 900L), reads.HistogramBounds);

        clock.Now = initial + Duration.FromMinutes(45);
        var missed = await Read(cursor);
        Assert.False(missed.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(4, missed.GetProperty("buckets").GetArrayLength());
        Assert.Equal((initial, clock.Now, 900L), reads.HistogramBounds);
        Assert.Equal(
            clock.Now.ToDateTimeOffset(),
            missed.GetProperty("buckets")[3].GetProperty("from").GetDateTimeOffset()
        );
        Assert.Equal(
            0,
            missed.GetProperty("buckets")[3].GetProperty("packetTypes").GetArrayLength()
        );

        Assert.Equal("INVALID_CURSOR", await Reject(cursor, "ROLLING_WEEK", "KUN"));
        Assert.Equal("INVALID_CURSOR", await Reject(cursor, "ROLLING_DAY", "VNO"));
        Assert.Equal("INVALID_CURSOR", await Reject("expired", "ROLLING_DAY", "KUN"));
        var week = await Read(window: "ROLLING_WEEK");
        Assert.Equal(84, week.GetProperty("buckets").GetArrayLength());
        var month = await Read(window: "ROLLING_MONTH");
        Assert.Equal(90, month.GetProperty("buckets").GetArrayLength());

        clock.Now = initial + Duration.FromDays(2);
        Assert.True((await Read(cursor)).GetProperty("isSnapshot").GetBoolean());

        async Task<JsonElement> Read(string? cursor = null, string window = "ROLLING_DAY")
        {
            using var result = await Execute(window, cursor, "KUN");
            Assert.False(
                result.RootElement.TryGetProperty("errors", out _),
                result.RootElement.ToString()
            );
            return result
                .RootElement.GetProperty("data")
                .GetProperty("meshPacketReceptionHistogram")
                .Clone();
        }

        async Task<string?> Reject(string? cursor, string window, string region)
        {
            using var result = await Execute(window, cursor, region);
            return ErrorCode(result);
        }

        Task<JsonDocument> Execute(string window, string? cursor, string region) =>
            ExecuteAsync(
                executor,
                query,
                null,
                CancellationToken.None,
                JsonSerializer.Serialize(
                    new
                    {
                        window,
                        cursor,
                        filter = new { regionCodes = new[] { region } },
                    }
                )
            );
    }

    [Theory]
    [InlineData("2024-01-01T12:06:30.000000001Z", "2026-12-01T15:07:08.000000001Z")]
    [InlineData("0001-01-01T00:00:00Z", "9999-12-31T23:59:59Z")]
    public async Task Packets_historical_histogram_preserves_exact_bounds_and_caps_bucket_count(
        string from,
        string to
    )
    {
        var reads = new HistogramReads();
        await using var app = Build(Environments.Development, true, browser: reads);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($filter: MeshPacketReceptionFilterInput!) {
              meshPacketReceptionHistogram(window: HISTORICAL, filter: $filter) {
                from to sampledAt nextRefreshCursor bucketWidthSeconds isSnapshot
                buckets { from to count }
              }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            JsonSerializer.Serialize(new { filter = new { arrivedFrom = from, arrivedTo = to } })
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var field = result
            .RootElement.GetProperty("data")
            .GetProperty("meshPacketReceptionHistogram");
        Assert.Equal(from, field.GetProperty("from").GetString());
        Assert.Equal(to, field.GetProperty("to").GetString());
        Assert.True(field.GetProperty("isSnapshot").GetBoolean());
        Assert.Equal(JsonValueKind.Null, field.GetProperty("sampledAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, field.GetProperty("nextRefreshCursor").ValueKind);
        var buckets = field.GetProperty("buckets");
        Assert.InRange(buckets.GetArrayLength(), 1, 120);
        Assert.Equal(from, buckets[0].GetProperty("from").GetString());
        Assert.Equal(to, buckets[buckets.GetArrayLength() - 1].GetProperty("to").GetString());
        Assert.All(buckets.EnumerateArray(), bucket =>
            Assert.Equal(0, bucket.GetProperty("count").GetInt64())
        );
    }

    private static WebApplication Build(
        string environment,
        bool enable,
        ReceptionReads? reads = null,
        HistogramReads? browser = null,
        PayloadReads? groups = null,
        ILiveReads? live = null,
        IClock? clock = null,
        string? cursorKey = TestCursorKey
    ) => GatewayApplication.Build(new() { EnvironmentName = environment }, builder =>
        {
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Gateway:EnableReceptionReads"] = enable.ToString(),
                    ["Gateway:CursorSigningKey"] = cursorKey,
                    ["ConnectionStrings:pulsas"] =
                        reads is null && browser is null && groups is null && live is null
                            ? null
                            : "Host=127.0.0.1;Database=unused",
                }
            );
            if (reads is not null)
            {
                builder.Services.AddSingleton<IReceptionReadManager>(reads);
            }
            if (browser is not null)
            {
                builder.Services.AddSingleton<IReceptionBrowserManager>(browser);
            }
            if (groups is not null)
            {
                builder.Services.AddSingleton<IMeshPacketPayloadReadManager>(groups);
            }
            if (live is not null)
            {
                builder.Services.AddSingleton<ILiveSubscriptionSource>(live);
                builder.Services.AddSingleton<IReceptionLiveReadManager>(live);
            }
            if (clock is not null)
            {
                builder.Services.AddSingleton(clock);
            }
        });

    [Theory]
    [InlineData(
        "{ a: meshPacketPayloads { pageInfo { hasNextPage } } b: meshPacketPayloads { pageInfo { hasNextPage } } c: meshPacketPayloads { pageInfo { hasNextPage } } d: meshPacketPayloads { pageInfo { hasNextPage } } }"
    )]
    [InlineData(
        "{ meshPacketPayloads(first: 4) { edges { node { receptions { pageInfo { hasNextPage } } } } } }"
    )]
    [InlineData(
        "{ meshPacketReceptions(first: 100) { edges { node { packet { ... on MeshPacket { receptionCount firstArrivedAt lastArrivedAt } } } } } }"
    )]
    [InlineData(
        """
            query { ...TwoLookups c: meshPacketById(id: "a") { ...Miss } d: meshPacketById(id: "b") { ...Miss } }
            fragment TwoLookups on Query { a: meshPacketById(id: "c") { ...Miss } b: meshPacketById(id: "d") { ...Miss } }
            fragment Miss on MeshPacketByIdResult { ... on MeshPacketNotFoundError { message } }
            """
    )]
    public async Task Excessive_payload_reads_are_rejected_before_database_access(string query)
    {
        var groups = new PayloadReads();
        var browser = new HistogramReads();
        await using var app = Build(
            Environments.Development,
            true,
            browser: browser,
            groups: groups
        );
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        using var result = await ExecuteAsync(executor, query, null, CancellationToken.None);
        Assert.Equal("HC0047", ErrorCode(result));
        Assert.Equal(0, groups.Calls);
    }

    [Fact]
    public async Task Control_discovery_is_read_from_both_exact_packet_and_shared_payload()
    {
        var id = Guid.NewGuid();
        var packet = ControlReception(
            new(
                0x92,
                WireControlSubtype.DiscoveryResponse,
                Response: new(0xEFDC1234, 2, -2.25, "aabbccddeeff1234", true)
            )
        ).Details!.Packet!;
        var groups = new PayloadReads
        {
            Payload = new(id, (short)PacketType.Control, 0, 1, 1, At, At, packet),
        };
        await using var app = Build(Environments.Development, true, groups: groups);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              meshPacketPayloadById(id: $id) { ... on MeshPacketPayload {
                firstPacket { payload { ...Discovery } }
                decodedPayload { ...Discovery }
              } }
            }
            fragment Discovery on ControlPayload {
              subtype subtypeCode
              discovery {
                __typename
                ... on ControlDiscoveryRequest { tag }
                ... on ControlDiscoveryResponse { tag claimedRoleCode reportedSnrDb publicKey publicKeyPrefix }
              }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            id.ToString(),
            CancellationToken.None
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var group = result.RootElement.GetProperty("data").GetProperty("meshPacketPayloadById");
        foreach (
            var control in new[]
            {
                group.GetProperty("firstPacket").GetProperty("payload"),
                group.GetProperty("decodedPayload"),
            }
        )
        {
            Assert.Equal("DISCOVERY_RESPONSE", control.GetProperty("subtype").GetString());
            Assert.Equal(0x92, control.GetProperty("subtypeCode").GetInt32());
            var response = control.GetProperty("discovery");
            Assert.Equal(
                "ControlDiscoveryResponse",
                response.GetProperty("__typename").GetString()
            );
            Assert.Equal(0xEFDC1234L, response.GetProperty("tag").GetInt64());
            Assert.Equal(2, response.GetProperty("claimedRoleCode").GetInt32());
            Assert.Equal(-2.25, response.GetProperty("reportedSnrDb").GetDouble());
            Assert.Equal(JsonValueKind.Null, response.GetProperty("publicKey").ValueKind);
            Assert.Equal("aabbccddeeff1234", response.GetProperty("publicKeyPrefix").GetString());
        }
    }

    [Fact]
    public async Task Control_receptions_query_filters_and_exposes_only_valid_discovery_details()
    {
        var browser = new HistogramReads
        {
            Receptions =
            [
                ControlReception(
                    new(
                        0x81,
                        WireControlSubtype.DiscoveryRequest,
                        Request: new(0xEFDC1234, 4, true, 1700000000)
                    )
                ),
                ControlReception(
                    new(
                        0x92,
                        WireControlSubtype.DiscoveryResponse,
                        Response: new(
                            0xEFDC1234,
                            2,
                            -2.25,
                            "aabbccddeeff1234000102030405060708090a0b0c0d0e0f1011121314151617",
                            false
                        )
                    )
                ),
                ControlReception(new(0x91, WireControlSubtype.DiscoveryResponse)),
                ControlReception(new(0xA2, (WireControlSubtype)10)),
                ControlReception(null, 1),
                ControlReception(null, pending: true),
            ],
        };
        await using var app = Build(Environments.Development, true, browser: browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var query = await File.ReadAllTextAsync(
            Path.Combine(
                AppContext.BaseDirectory,
                "fixtures",
                "graphql",
                "control-receptions.graphql"
            ),
            CancellationToken.None
        );
        using var result = await ExecuteAsync(executor, query, null, CancellationToken.None);
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.Equal(
            PacketType.Control,
            Assert.Single(Assert.IsType<ReceptionFilter>(browser.ReceptionFilter).PacketTypes)
        );

        var nodes = result
            .RootElement.GetProperty("data")
            .GetProperty("meshPacketReceptions")
            .GetProperty("edges")
            .EnumerateArray()
            .Select(edge => edge.GetProperty("node"))
            .ToArray();
        var payloads = nodes
            .Select(node => node.GetProperty("packet").GetProperty("payload"))
            .ToArray();
        Assert.Equal("DISCOVERY_REQUEST", payloads[0].GetProperty("subtype").GetString());
        Assert.Equal(0x81, payloads[0].GetProperty("subtypeCode").GetInt32());
        var request = payloads[0].GetProperty("discovery");
        Assert.Equal("ControlDiscoveryRequest", request.GetProperty("__typename").GetString());
        Assert.Equal(0xEFDC1234L, request.GetProperty("tag").GetInt64());
        Assert.Equal(4, request.GetProperty("roleFilter").GetInt32());
        Assert.True(request.GetProperty("prefixOnly").GetBoolean());
        Assert.Equal("2023-11-14T22:13:20Z", request.GetProperty("since").GetString());

        Assert.Equal(4.25, nodes[1].GetProperty("snr").GetDouble());
        var response = payloads[1].GetProperty("discovery");
        Assert.Equal("ControlDiscoveryResponse", response.GetProperty("__typename").GetString());
        Assert.Equal(-2.25, response.GetProperty("reportedSnrDb").GetDouble());
        Assert.Equal(64, response.GetProperty("publicKey").GetString()!.Length);
        Assert.Equal(JsonValueKind.Null, response.GetProperty("publicKeyPrefix").ValueKind);

        Assert.Equal("DISCOVERY_RESPONSE", payloads[2].GetProperty("subtype").GetString());
        Assert.Equal("UNKNOWN", payloads[3].GetProperty("subtype").GetString());
        Assert.Equal(JsonValueKind.Null, payloads[4].GetProperty("subtype").ValueKind);
        Assert.All(payloads[2..5], payload =>
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("discovery").ValueKind)
        );
        Assert.Equal(JsonValueKind.Null, payloads[5].ValueKind);
    }

    [Fact]
    public async Task Packet_search_trims_the_plain_term_and_scopes_cursor_to_it()
    {
        var browser = new HistogramReads { Receptions = [ControlReception(null)] };
        await using var app = Build(Environments.Development, true, browser: browser);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($search: MeshPacketSearchInput!, $after: Cursor) {
              meshPacketReceptions(first: 1, search: $search, after: $after) {
                edges { cursor node { packet { ... on MeshPacket { displayAlias } } } }
              }
            }
            """;
        using var first = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            """{"search":{"term":"  abcde12345  "}}"""
        );
        Assert.False(
            first.RootElement.TryGetProperty("errors", out _),
            first.RootElement.ToString()
        );
        Assert.Equal(new PacketSearch("abcde12345"), browser.ReceptionFilter?.Search);
        var cursor = first
            .RootElement.GetProperty("data")
            .GetProperty("meshPacketReceptions")
            .GetProperty("edges")[0]
            .GetProperty("cursor")
            .GetString();
        using var wrong = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            JsonSerializer.Serialize(new { search = new { term = "abcde12" }, after = cursor })
        );
        Assert.Equal(
            "INVALID_CURSOR",
            wrong
                .RootElement.GetProperty("errors")[0]
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()
        );
    }

    private static ReadReceptionResult ControlReception(
        ControlPayloadFacts? facts,
        short payloadVersion = 0,
        bool pending = false
    )
    {
        var packet = new PacketRow(
            Guid.NewGuid(),
            "short",
            new byte[32],
            PacketType.Control,
            RouteType.Direct,
            1,
            [],
            payloadVersion,
            pending ? null : new(Control: facts),
            PacketSignatureStatus.NotChecked,
            null
        );
        return new(Guid.NewGuid(), At, null, -85, 4.25, packet.Id, new(null, null, null, packet));
    }

    [Fact]
    public async Task Payload_packets_and_receptions_keep_their_distinct_page_keys()
    {
        var payloadId = Guid.NewGuid();
        var packet = new PacketRow(
            Guid.NewGuid(),
            "short",
            new byte[32],
            PacketType.GroupText,
            RouteType.Direct,
            1,
            [],
            0,
            new(DestinationHash: "3a"),
            PacketSignatureStatus.NotChecked,
            null
        );
        var groups = new PayloadReads
        {
            Payload = new(payloadId, (short)PacketType.GroupText, 0, 1, 1, At, At, packet),
        };
        await using var app = Build(Environments.Development, true, groups: groups);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query($id: ID!, $after: Cursor) {
              meshPacketPayloadById(id: $id) { ... on MeshPacketPayload {
                packets(first: 1, after: $after) { edges { cursor node { id } } }
                receptions(first: 1) { edges { node { id } } }
              } }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            payloadId.ToString(),
            CancellationToken.None
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var payload = result.RootElement.GetProperty("data").GetProperty("meshPacketPayloadById");
        var edge = Assert.Single(
            payload.GetProperty("packets").GetProperty("edges").EnumerateArray()
        );
        Assert.Equal(packet.Id, edge.GetProperty("node").GetProperty("id").GetGuid());
        Assert.Empty(payload.GetProperty("receptions").GetProperty("edges").EnumerateArray());
        Assert.Equal(new PacketPage(payloadId, 2, null), Assert.Single(groups.PacketPages));
        Assert.Equal(
            new ReceptionPage(payloadId, false, 2, null),
            Assert.Single(groups.ReceptionPages)
        );

        using var tail = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            JsonSerializer.Serialize(
                new { id = payloadId, after = edge.GetProperty("cursor").GetString() }
            )
        );
        Assert.False(tail.RootElement.TryGetProperty("errors", out _), tail.RootElement.ToString());
        Assert.Equal(new PacketPage(payloadId, 2, packet.Id), Assert.Single(groups.PacketPages));
    }

    [Fact]
    public async Task Traversing_shared_payload_cycle_is_bounded_before_database_access()
    {
        var groups = new PayloadReads();
        await using var app = Build(Environments.Development, true, groups: groups);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        const string query = """
            query ($id: ID!) {
              meshPacketPayloadById(id: $id) { ... on MeshPacketPayload {
                firstPacket { sharedPayload { firstPacket { sharedPayload {
                  firstPacket { sharedPayload { id } }
                } } } }
              } }
            }
            """;
        using var result = await ExecuteAsync(
            executor,
            query,
            ReceptionId.ToString(),
            CancellationToken.None
        );
        Assert.Equal("HC0047", ErrorCode(result));
        Assert.Equal(0, groups.Calls);
    }

    [Theory]
    [InlineData("meshPacketPayloadById", "MeshPacketPayloadNotFoundError")]
    [InlineData("meshPacketById", "MeshPacketNotFoundError")]
    public async Task Lookup_batches_aliases_and_returns_typed_misses(
        string field,
        string errorType
    )
    {
        var groups = new PayloadReads();
        await using var app = Build(Environments.Development, true, groups: groups);
        var executor = await GetExecutorAsync(app, CancellationToken.None);
        var query = $$"""
            query ($id: ID!, $other: ID!) {
              a: {{field}}(id: $id) { __typename ... on {{errorType}} { message } }
              b: {{field}}(id: $id) { __typename }
              c: {{field}}(id: $other) { __typename }
            }
            """;
        var other = Guid.NewGuid();
        using var result = await ExecuteAsync(
            executor,
            query,
            null,
            CancellationToken.None,
            JsonSerializer.Serialize(new { id = ReceptionId, other })
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.All(result.RootElement.GetProperty("data").EnumerateObject(), item =>
            Assert.Equal(errorType, item.Value.GetProperty("__typename").GetString())
        );
        Assert.Equal(1, groups.Calls);
        Assert.Equal(new[] { ReceptionId, other }.Order(), groups.LookupIds.Order());
    }

    internal class PayloadReads : IMeshPacketPayloadReadManager
    {
        private int calls;
        public int Calls => calls;
        public ImmutableArray<Guid> LookupIds { get; private set; } = [];
        public PacketRow? Packet { get; init; }
        public PayloadRow? Payload { get; init; }
        public ImmutableArray<PacketPage> PacketPages { get; private set; } = [];
        public ImmutableArray<ReceptionPage> ReceptionPages { get; private set; } = [];

        public Task<ImmutableArray<PayloadRow>> ReadPayloadsAsync(
            int limit,
            Position? after,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(ImmutableArray<PayloadRow>.Empty);
        }

        public Task<ImmutableArray<PayloadRow>> ReadPayloadsByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref calls);
            LookupIds = [.. ids];
            return Task.FromResult<ImmutableArray<PayloadRow>>(
                Payload is { } row && ids.Contains(row.Id) ? [row] : []
            );
        }

        public Task<ImmutableArray<PacketPageRow>> ReadPacketsAsync(
            IReadOnlyList<PacketPage> pages,
            CancellationToken cancellationToken
        )
        {
            PacketPages = [.. pages];
            return Task.FromResult<ImmutableArray<PacketPageRow>>(
                Payload is { } row
                && Assert.Single(pages).After is null
                && pages[0].PayloadId == row.Id
                    ? [new(0, row.FirstPacket)]
                    : []
            );
        }

        public Task<ImmutableArray<PacketRow>> ReadPacketsByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref calls);
            LookupIds = [.. ids];
            return Task.FromResult<ImmutableArray<PacketRow>>(
                Packet is { } packet && ids.Contains(packet.Id) ? [packet] : []
            );
        }

        public Task<ImmutableArray<ReceptionPageRow>> ReadHistoryAsync(
            IReadOnlyList<ReceptionPage> pages,
            CancellationToken cancellationToken
        )
        {
            ReceptionPages = [.. pages];
            return Task.FromResult(ImmutableArray<ReceptionPageRow>.Empty);
        }

        public Task<ImmutableArray<PacketStatsRow>> ReadPacketStatsAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private static async Task<IRequestExecutor> GetExecutorAsync(
        WebApplication app,
        CancellationToken cancellationToken
    ) =>
        await app
            .Services.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync(cancellationToken: cancellationToken);

    private static async Task<JsonDocument> ExecuteAsync(
        IRequestExecutor executor,
        string query,
        string? id,
        CancellationToken cancellationToken,
        string? variables = null,
        string? operation = null
    )
    {
        var request = OperationRequestBuilder
            .New()
            .SetDocument(query)
            .SetOperationName(operation)
            .SetVariableValues(
                variables ?? (id is null ? "{}" : JsonSerializer.Serialize(new { id }))
            )
            .Build();
        await using var result = await executor.ExecuteAsync(request, cancellationToken);
        return FormatResult(Assert.IsType<OperationResult>(result));
    }

    private static JsonDocument FormatResult(OperationResult result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        new JsonResultFormatter().Format(result, buffer);
        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private static JsonElement Reception(JsonDocument result)
    {
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        return result.RootElement.GetProperty("data").GetProperty("meshPacketReceptionById");
    }

    private static string? ErrorCode(JsonDocument result) =>
        result
            .RootElement.GetProperty("errors")[0]
            .GetProperty("extensions")
            .GetProperty("code")
            .GetString();

    private class HistogramReads : IReceptionBrowserManager
    {
        private int histogramCalls;
        public int Calls => histogramCalls;
        public (Instant From, Instant To, long Width) HistogramBounds { get; private set; }
        public ReceptionFilter? LastFilter { get; private set; }
        public ReceptionFilter? ReceptionFilter { get; private set; }
        public RegionRow? Region { get; init; }
        public ImmutableArray<ObserverRow>? Observers { get; init; }
        public ImmutableArray<ReadReceptionResult>? Receptions { get; init; }

        public Task<ImmutableArray<HistogramCount>> ReadHistogramAsync(
            ReceptionFilter filter,
            Instant from,
            Instant to,
            long intervalSeconds,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref histogramCalls);
            LastFilter = filter;
            HistogramBounds = (from, to, intervalSeconds);
            return Task.FromResult(ImmutableArray<HistogramCount>.Empty);
        }

        public Task<ReceptionHistoryPage> ReadReceptionsAsync(
            ReceptionFilter filter,
            int limit,
            Position? boundary,
            bool backward,
            Guid? aroundReceptionId,
            CancellationToken cancellationToken
        )
        {
            ReceptionFilter = filter;
            var rows = Receptions ?? throw new NotSupportedException();
            if (
                aroundReceptionId is { } id
                && rows.FirstOrDefault(row => row.Id == id) is { } anchor
            )
            {
                var index = rows.IndexOf(anchor);
                return Task.FromResult(
                    new ReceptionHistoryPage([.. rows.Skip(index).Take(limit)], index > 0)
                );
            }
            if (boundary is not null)
            {
                var row = rows.Single(row =>
                    row.Id == boundary.Id && row.ArrivedAt == boundary.Time
                );
                var index = rows.IndexOf(row);
                return Task.FromResult(
                    new ReceptionHistoryPage(
                        [
                            .. (backward ? rows.Take(index).Reverse() : rows.Skip(index + 1)).Take(
                                limit
                            ),
                        ],
                        backward
                    )
                );
            }
            if (backward)
            {
                return Task.FromResult(
                    new ReceptionHistoryPage([.. rows.Reverse().Take(limit)], false)
                );
            }
            return Task.FromResult(new ReceptionHistoryPage([.. rows.Take(limit)], false));
        }

        public Task<ImmutableArray<ObserverRow>> ReadObserversAsync(
            string? name,
            Instant? onlineAfter,
            bool? online,
            int limit,
            Position? after,
            CancellationToken cancellationToken
        ) => Task.FromResult(Observers ?? throw new NotSupportedException());

        public Task<ImmutableArray<ObserverRow>> ReadObserversByPublicKeysAsync(
            IReadOnlyList<byte[]> publicKeys,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<ImmutableArray<ObserverPacketStats>> ReadObserverPacketStatsAsync(
            IReadOnlyList<Guid> ids,
            Instant now,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<ImmutableArray<RegionRow>> ReadRegionsAsync(
            int limit,
            string? afterCode,
            CancellationToken cancellationToken
        ) => Task.FromResult<ImmutableArray<RegionRow>>(Region is { } row ? [row] : []);

        public Task<string?> ReadRegionCodeAsync(
            Guid regionId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }

    private class HistogramClock : IClock
    {
        public Instant Now { get; set; }

        public Instant GetCurrentInstant() => Now;
    }

    private interface ILiveReads : ILiveSubscriptionSource, IReceptionLiveReadManager;

    private class PacketLiveReads(ReadReceptionResult row) : ILiveReads
    {
        public async IAsyncEnumerable<Guid> ReadProcessedReceptionsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return row.Id;
        }

        public IAsyncEnumerable<Guid> ReadAddedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadUpsertedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadChangedNodesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadChangedObserversAsync(
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<ReadReceptionResult?> ReadMatchingReceptionAsync(
            Guid id,
            ReceptionFilter filter,
            CancellationToken cancellationToken
        ) => Task.FromResult<ReadReceptionResult?>(row.Id == id ? row : null);

        public Task<ObserverRow?> ReadObserverAsync(Guid id, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private class ObserverLiveReads(ObserverRow observer) : ILiveReads
    {
        public IAsyncEnumerable<Guid> ReadProcessedReceptionsAsync(
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadAddedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadUpsertedMessagesAsync(
            Guid channelId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public IAsyncEnumerable<Guid> ReadChangedNodesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<Guid> ReadChangedObserversAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return observer.Id;
        }

        public Task<ReadReceptionResult?> ReadMatchingReceptionAsync(
            Guid id,
            ReceptionFilter filter,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<ObserverRow?> ReadObserverAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<ObserverRow?>(id == observer.Id ? observer : null);
    }

    private class ReceptionReads : IReceptionReadManager
    {
        public int ReceivedLookups { get; private set; }
        public int AssessmentReads { get; private set; }
        public ReadPathAssessmentResult? Assessment { get; set; }
        public ReceptionReadDetails? Details { get; init; }
        public bool Fail { get; init; }
        public ReadPathAssessmentError? AssessmentError { get; init; }

        public Task<ImmutableArray<ReadReceptionResult>> ReadReceptionsByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        )
        {
            ReceivedLookups++;
            if (Fail)
            {
                throw new InvalidOperationException("fixture read failure");
            }
            return Task.FromResult<ImmutableArray<ReadReceptionResult>>(
                ids.Contains(ReceptionId)
                    ? [new(ReceptionId, At, null, -85, 4.25, Details?.Packet?.Id, Details)]
                    : []
            );
        }

        public Task<Dictionary<Guid, ReadPathAssessmentOutcome>> ReadPathAssessmentsAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        )
        {
            AssessmentReads++;
            Dictionary<Guid, ReadPathAssessmentOutcome> results = [];
            if (ids.Contains(ReceptionId))
            {
                if (AssessmentError is { } error)
                {
                    results.Add(
                        ReceptionId,
                        new(Either<ReadPathAssessmentError, ReadPathAssessmentResult>.Left(error))
                    );
                }
                else if (Assessment is { } assessment)
                {
                    results.Add(ReceptionId, new(assessment));
                }
            }
            return Task.FromResult(results);
        }
    }
}
