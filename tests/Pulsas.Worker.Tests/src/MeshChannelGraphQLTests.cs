using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Funcky.Monads;
using HotChocolate.Execution;
using HotChocolate.Transport.Formatters;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Pulsas.Gateway.ApiService;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Paths;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.Worker.Tests;

public class MeshChannelGraphQLTests
{
    [Fact]
    public async Task Public_directory_and_private_lookup_are_distinguished_from_empty_message_history()
    {
        var reads = new MeshChannelReads();
        await using var app = Build(reads);
        var executor = await app
            .Services.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync();
        var schema = executor.Schema.ToString();
        Assert.Contains("meshChannelById(id: ID!): MeshChannelByIdResult", schema);
        Assert.Contains("meshChannelMessageById(id: ID!): MeshChannelMessageByIdResult", schema);
        Assert.Contains("packetPayload: MeshPacketPayload!", schema);
        Assert.Contains(
            "messages(first: Int, after: Cursor): MeshChannelMessageConnection!",
            schema
        );
        Assert.Contains(
            "receptions(first: Int, after: Cursor): MeshChannelMessageReceptionConnection!",
            schema
        );
        Assert.Contains("totalCount: Long!", schema);
        Assert.Contains("slicingArgumentDefaultValue: 20", schema);
        var channelFields = schema[
            (schema.IndexOf("type MeshChannel {", StringComparison.Ordinal))..
        ];
        channelFields = channelFields[..channelFields.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.DoesNotContain("packetCount", channelFields);
        Assert.DoesNotContain("distinctObserverCount", channelFields);

        var channelId = Guid.NewGuid();
        reads.Channels = [new(channelId, "#public", ChannelKind.Hashtag)];
        using var result = await Execute(
            executor,
            """
            query($id: ID!) {
              meshChannels(first: 1) { edges { node { id name kind latestMessage { id } messages(first: 1) { edges { node { id } } } } } pageInfo { hasNextPage endCursor } }
              meshChannelById(id: $id) { __typename }
            }
            """,
            new { id = Guid.NewGuid() }
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        Assert.Equal(
            "MeshChannelNotFoundError",
            result
                .RootElement.GetProperty("data")
                .GetProperty("meshChannelById")
                .GetProperty("__typename")
                .GetString()
        );
        var channel = Assert
            .Single(
                result
                    .RootElement.GetProperty("data")
                    .GetProperty("meshChannels")
                    .GetProperty("edges")
                    .EnumerateArray()
            )
            .GetProperty("node");
        Assert.Equal(channelId, channel.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, channel.GetProperty("latestMessage").ValueKind);
        Assert.Empty(channel.GetProperty("messages").GetProperty("edges").EnumerateArray());
        Assert.Equal(1, reads.ChannelReads);

        using var tooMany = await Execute(
            executor,
            "{ meshChannels(first: 1) { edges { node { messages(first: 101) { edges { node { id } } } } } } }",
            new { }
        );
        Assert.True(tooMany.RootElement.TryGetProperty("errors", out _));
        Assert.Equal(2, reads.ChannelReads);
        using var expensive = await Execute(
            executor,
            """
            { meshChannels(first: 100) { edges { node {
              messages(first: 100) { edges { node { receptions(first: 100) { edges { node { id } } } } } }
            } } } }
            """,
            new { }
        );
        Assert.True(expensive.RootElement.TryGetProperty("errors", out var admissionErrors));
        Assert.Contains(admissionErrors.EnumerateArray(), error =>
            error
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString()!
                .Equals("HC0047", StringComparison.Ordinal)
        );
        Assert.Equal(2, reads.ChannelReads);
    }

    [Fact]
    public async Task Reception_pages_preserve_totals_and_cursor_scope()
    {
        var first = Guid.NewGuid();
        var other = Guid.NewGuid();
        var channel = Guid.NewGuid();
        var newest = Guid.NewGuid();
        var older = Guid.NewGuid();
        var olderAt = Instant.FromUtc(2026, 11, 18, 12, 0);
        var newestAt = olderAt + Duration.FromSeconds(1);
        var reads = new MeshChannelReads
        {
            Channels = [new(channel, "#public", ChannelKind.Hashtag)],
            Messages =
            [
                new(
                    first,
                    channel,
                    "first",
                    null,
                    olderAt,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    olderAt,
                    newestAt
                ),
                new(
                    other,
                    channel,
                    "other",
                    null,
                    olderAt,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    olderAt,
                    olderAt
                ),
            ],
            Receptions = [(first, newest, newestAt), (first, older, olderAt)],
        };
        await using var app = Build(reads);
        var executor = await app
            .Services.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync();
        const string query = """
            query($id: ID!, $other: ID!, $after: Cursor) {
              a: meshChannelMessageById(id: $id) { ...Evidence }
              b: meshChannelMessageById(id: $other) { ...Evidence }
            }
            fragment Evidence on MeshChannelMessageByIdResult {
              ... on MeshChannelMessage {
                channel { id name }
                receptions(first: 1, after: $after) {
                  totalCount edges { cursor node { id } }
                  pageInfo { hasNextPage hasPreviousPage startCursor endCursor }
                }
              }
            }
            """;
        using var head = await Execute(executor, query, new { id = first, other });
        var headPage = Page(head, "a");
        var linked = head.RootElement.GetProperty("data").GetProperty("a").GetProperty("channel");
        Assert.Equal(channel, linked.GetProperty("id").GetGuid());
        Assert.Equal("#public", linked.GetProperty("name").GetString());
        Assert.Equal(2, headPage.GetProperty("totalCount").GetInt64());
        Assert.Equal(newest, ReceptionId(headPage));
        Assert.True(headPage.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        AssertPageCursors(headPage);
        var empty = Page(head, "b");
        Assert.Equal(0, empty.GetProperty("totalCount").GetInt64());
        Assert.Empty(empty.GetProperty("edges").EnumerateArray());
        var requested = reads.ReceptionRequests.ToArray();
        Assert.Equal(
            new[] { first, other }.Order(),
            requested.Select(page => page.MessageId).Order()
        );
        Assert.All(requested, page => Assert.True(page.IncludeTotalCount));

        var after = headPage.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        using var tail = await Execute(
            executor,
            query,
            new
            {
                id = first,
                other,
                after,
            }
        );
        var tailPage = Page(tail, "a");
        Assert.Equal(older, ReceptionId(tailPage));
        Assert.Equal(2, tailPage.GetProperty("totalCount").GetInt64());
        Assert.False(tailPage.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        AssertPageCursors(tailPage);
        Assert.Equal("INVALID_CURSOR", ErrorCode(tail));
        Assert.Equal(first, Assert.Single(reads.ReceptionRequests.Skip(2)).MessageId);

        after = tailPage.GetProperty("pageInfo").GetProperty("endCursor").GetString();
        using var exhausted = await Execute(
            executor,
            query,
            new
            {
                id = first,
                other,
                after,
            }
        );
        var exhaustedPage = Page(exhausted, "a");
        Assert.Equal(2, exhaustedPage.GetProperty("totalCount").GetInt64());
        Assert.Empty(exhaustedPage.GetProperty("edges").EnumerateArray());
        var exhaustedInfo = exhaustedPage.GetProperty("pageInfo");
        Assert.False(exhaustedInfo.GetProperty("hasNextPage").GetBoolean());
        Assert.False(exhaustedInfo.GetProperty("hasPreviousPage").GetBoolean());
        Assert.Equal(JsonValueKind.Null, exhaustedInfo.GetProperty("startCursor").ValueKind);
        Assert.Equal(JsonValueKind.Null, exhaustedInfo.GetProperty("endCursor").ValueKind);

        using var invalid = await Execute(
            executor,
            query,
            new
            {
                id = first,
                other,
                after = after + "x",
            }
        );
        Assert.All(invalid.RootElement.GetProperty("errors").EnumerateArray(), error =>
            Assert.Equal(
                "INVALID_CURSOR",
                error.GetProperty("extensions").GetProperty("code").GetString()
            )
        );
        Assert.Equal(4, reads.ReceptionRequests.Count);

        static JsonElement Page(JsonDocument result, string alias) =>
            result.RootElement.GetProperty("data").GetProperty(alias).GetProperty("receptions");

        static Guid ReceptionId(JsonElement page) =>
            Assert
                .Single(page.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid();

        static void AssertPageCursors(JsonElement page)
        {
            var cursor = Assert
                .Single(page.GetProperty("edges").EnumerateArray())
                .GetProperty("cursor")
                .GetString();
            Assert.False(string.IsNullOrEmpty(cursor));
            var info = page.GetProperty("pageInfo");
            Assert.False(info.GetProperty("hasPreviousPage").GetBoolean());
            Assert.Equal(cursor, info.GetProperty("startCursor").GetString());
            Assert.Equal(cursor, info.GetProperty("endCursor").GetString());
        }

        static string? ErrorCode(JsonDocument result) =>
            Assert
                .Single(result.RootElement.GetProperty("errors").EnumerateArray())
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString();
    }

    [Fact]
    public async Task Reception_count_selection_respects_aliases_fragments_and_directives()
    {
        var id = Guid.NewGuid();
        var reception = Guid.NewGuid();
        var at = Instant.FromUnixTimeSeconds(100);
        var reads = new MeshChannelReads
        {
            Messages =
            [
                new(
                    id,
                    Guid.NewGuid(),
                    "message",
                    null,
                    at,
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    at,
                    at
                ),
            ],
            Receptions = [(id, reception, at)],
        };
        await using var app = Build(reads);
        var executor = await app
            .Services.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync();
        using var result = await Execute(
            executor,
            """
            query($id: ID!, $include: Boolean!, $skip: Boolean!) {
              meshChannelMessageById(id: $id) { ... on MeshChannelMessage {
                plain: receptions(first: 1) { edges { node { id } } }
                counted: receptions(first: 1) { ...Count @include(if: $include) }
                skipped: receptions(first: 1) { edges { node { id } } ...Count @skip(if: $skip) }
              } }
            }
            fragment Count on MeshChannelMessageReceptionConnection { total: totalCount }
            """,
            new
            {
                id,
                include = true,
                skip = true,
            }
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var message = result.RootElement.GetProperty("data").GetProperty("meshChannelMessageById");
        Assert.Equal(1, message.GetProperty("counted").GetProperty("total").GetInt64());
        Assert.False(message.GetProperty("skipped").TryGetProperty("total", out _));
        Assert.Equal(
            new[] { false, true },
            reads.ReceptionRequests.Select(page => page.IncludeTotalCount).Order()
        );
    }

    [Fact]
    public async Task Message_payload_can_be_traversed_to_exact_packet_receptions()
    {
        var id = Guid.NewGuid();
        var payloadId = Guid.NewGuid();
        var at = Instant.FromUnixTimeSeconds(100);
        var packet = new PacketRow(
            Guid.NewGuid(),
            "short",
            new byte[32],
            PacketType.GroupText,
            RouteType.Flood,
            1,
            ["11"],
            0,
            null,
            PacketSignatureStatus.NotChecked,
            null
        );
        var reads = new MeshChannelReads
        {
            Messages = [new(id, Guid.NewGuid(), "message", null, at, packet.Id, payloadId, at, at)],
        };
        var payloadReads = new ReceptionGraphQLTests.PayloadReads
        {
            Payload = new(payloadId, (short)PacketType.GroupText, 0, 1, 2, at, at, packet),
        };
        await using var app = Build(reads, payloadReads);
        var executor = await app
            .Services.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync();
        using var result = await Execute(
            executor,
            """
            query($id: ID!) {
              meshChannelMessageById(id: $id) { ... on MeshChannelMessage {
                packetPayload {
                  id receptionCount
                  packets(first: 1) { edges { node {
                    id routeType pathHops { prefix }
                    receptions(first: 1) { edges { node { observer { id } } } }
                  } } }
                }
              } }
            }
            """,
            new { id }
        );
        Assert.False(
            result.RootElement.TryGetProperty("errors", out _),
            result.RootElement.ToString()
        );
        var payload = result
            .RootElement.GetProperty("data")
            .GetProperty("meshChannelMessageById")
            .GetProperty("packetPayload");
        Assert.Equal(payloadId, payload.GetProperty("id").GetGuid());
        Assert.Equal(2L, payload.GetProperty("receptionCount").GetInt64());
        var variant = Assert
            .Single(payload.GetProperty("packets").GetProperty("edges").EnumerateArray())
            .GetProperty("node");
        Assert.Equal(packet.Id, variant.GetProperty("id").GetGuid());
        Assert.Equal("FLOOD", variant.GetProperty("routeType").GetString());
        Assert.Equal(
            "11",
            Assert
                .Single(variant.GetProperty("pathHops").EnumerateArray())
                .GetProperty("prefix")
                .GetString()
        );
        Assert.Equal(payloadId, Assert.Single(payloadReads.LookupIds));
        Assert.Equal(
            new IMeshPacketPayloadReadManager.ReceptionPage(packet.Id, true, 2, null),
            Assert.Single(payloadReads.ReceptionPages)
        );
    }

    private static WebApplication Build(
        MeshChannelReads reads,
        IMeshPacketPayloadReadManager? payloads = null
    ) => GatewayApplication.Build(new() { EnvironmentName = "Development" }, builder =>
        {
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Gateway:EnableReceptionReads"] = "true",
                    ["Gateway:CursorSigningKey"] = ReceptionGraphQLTests.TestCursorKey,
                    ["ConnectionStrings:pulsas"] = "Host=127.0.0.1;Database=unused",
                }
            );
            builder.Services.AddSingleton<IMeshChannelReadManager>(reads);
            if (payloads is not null)
            {
                builder.Services.AddSingleton(payloads);
            }
        });

    private static async Task<JsonDocument> Execute(
        IRequestExecutor executor,
        string query,
        object variables
    )
    {
        await using var result = await executor.ExecuteAsync(
            OperationRequestBuilder
                .New()
                .SetDocument(query)
                .SetVariableValues(JsonSerializer.Serialize(variables))
                .Build()
        );
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        new JsonResultFormatter().Format(Assert.IsType<OperationResult>(result), buffer);
        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    private class MeshChannelReads : IMeshChannelReadManager
    {
        public int ChannelReads { get; private set; }
        public ImmutableArray<ChannelRow> Channels { get; set; } = [];
        public ImmutableArray<MessageRow> Messages { get; init; } = [];
        public ImmutableArray<(
            Guid MessageId,
            Guid Id,
            Instant ArrivedAt
        )> Receptions { get; init; } = [];
        public ConcurrentQueue<ReceptionPage> ReceptionRequests { get; } = new();

        public Task<ImmutableArray<ChannelRow>> ReadChannelsAsync(
            int limit,
            Guid? after,
            CancellationToken cancellationToken
        )
        {
            ChannelReads++;
            return Task.FromResult(
                Channels
                    .Where(channel => after is null || channel.Id.CompareTo(after.Value) > 0)
                    .Take(limit)
                    .ToImmutableArray()
            );
        }

        public Task<ImmutableArray<ChannelRow>> ReadPublicChannelsByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        ) => Task.FromResult(Channels.Where(row => ids.Contains(row.Id)).ToImmutableArray());

        public Task<ImmutableArray<MessageRow>> ReadPublicMessagesByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        ) => Task.FromResult(Messages.Where(row => ids.Contains(row.Id)).ToImmutableArray());

        public Task<ImmutableArray<MessageRow>> ReadLatestMessagesAsync(
            IReadOnlyList<Guid> channelIds,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<MessageRow>.Empty);

        public Task<ImmutableArray<MessagePageRow>> ReadMessagesAsync(
            IReadOnlyList<MessagePage> pages,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<MessagePageRow>.Empty);

        public Task<Dictionary<ReceptionPage, ReceptionPageResult>> ReadReceptionsAsync(
            IReadOnlyList<ReceptionPage> pages,
            CancellationToken cancellationToken
        )
        {
            foreach (var page in pages)
            {
                ReceptionRequests.Enqueue(page);
            }
            return Task.FromResult(
                pages.ToDictionary(
                    page => page,
                    page => new ReceptionPageResult(
                        [
                            .. Receptions
                                .Where(row =>
                                    row.MessageId == page.MessageId
                                    && (
                                        page.AfterTime is null
                                        || row.ArrivedAt < page.AfterTime.Value
                                    )
                                )
                                .Take(page.Limit)
                                .Select(row => new ReadReceptionResult(
                                    row.Id,
                                    row.ArrivedAt,
                                    null,
                                    null,
                                    null,
                                    null
                                )),
                        ],
                        page.IncludeTotalCount
                            ? Option.Some(
                                Receptions.LongCount(row => row.MessageId == page.MessageId)
                            )
                            : Option<long>.None
                    )
                )
            );
        }
    }
}
