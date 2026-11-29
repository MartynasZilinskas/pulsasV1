using System.Collections.Immutable;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Transport.Formatters;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Pulsas.Gateway.ApiService;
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
    public async Task Reception_pages_batch_across_messages_and_preserve_totals_and_cursor_scope()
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
            Messages =
            [
                new(first, channel, "first", null, olderAt, Guid.NewGuid(), olderAt, newestAt),
                new(other, channel, "other", null, olderAt, Guid.NewGuid(), olderAt, olderAt),
            ],
            Receptions = [(first, newest, newestAt), (first, older, olderAt)],
        };
        var receptionReads = new ReceptionReads
        {
            Receptions =
            [
                new(older, olderAt, null, null, null, null),
                new(newest, newestAt, null, null, null, null),
            ],
        };
        await using var app = Build(reads, receptionReads);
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
                receptions(first: 1, after: $after) {
                  totalCount edges { node { id } } pageInfo { hasNextPage endCursor }
                }
              }
            }
            """;
        using var head = await Execute(executor, query, new { id = first, other });
        var headPage = Page(head, "a");
        Assert.Equal(2, headPage.GetProperty("totalCount").GetInt64());
        Assert.Equal(newest, ReceptionId(headPage));
        Assert.True(headPage.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var empty = Page(head, "b");
        Assert.Equal(0, empty.GetProperty("totalCount").GetInt64());
        Assert.Empty(empty.GetProperty("edges").EnumerateArray());
        Assert.Equal(new[] { first, other }.Order(), Assert.Single(reads.ReceptionBatches).Order());
        Assert.Equal(new[] { first, other }.Order(), Assert.Single(reads.CountBatches).Order());
        Assert.Equal(
            new[] { newest, older }.Order(),
            Assert.Single(receptionReads.Batches).Order()
        );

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
        Assert.Equal("INVALID_CURSOR", ErrorCode(tail));
        Assert.Equal(first, Assert.Single(reads.ReceptionBatches[1]));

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
        Assert.Equal(3, reads.ReceptionBatches.Count);

        static JsonElement Page(JsonDocument result, string alias) =>
            result.RootElement.GetProperty("data").GetProperty(alias).GetProperty("receptions");

        static Guid ReceptionId(JsonElement page) =>
            Assert
                .Single(page.GetProperty("edges").EnumerateArray())
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid();

        static string? ErrorCode(JsonDocument result) =>
            Assert
                .Single(result.RootElement.GetProperty("errors").EnumerateArray())
                .GetProperty("extensions")
                .GetProperty("code")
                .GetString();
    }

    private static WebApplication Build(
        MeshChannelReads reads,
        ReceptionReads? receptionReads = null
    ) => GatewayApplication.Build(new() { EnvironmentName = "Development" }, builder =>
        {
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Gateway:EnableReceptionReads"] = "true",
                    ["ConnectionStrings:pulsas"] = "Host=127.0.0.1;Database=unused",
                }
            );
            builder.Services.AddSingleton<IMeshChannelReadManager>(reads);
            builder.Services.AddSingleton<IReceptionReadManager>(
                receptionReads ?? new ReceptionReads()
            );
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
        public List<Guid[]> ReceptionBatches { get; } = [];
        public List<Guid[]> CountBatches { get; } = [];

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
        ) => Task.FromResult(ImmutableArray<ChannelRow>.Empty);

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

        public Task<ImmutableArray<ReceptionPageSliceRow>> ReadReceptionsAsync(
            IReadOnlyList<ReceptionPage> pages,
            CancellationToken cancellationToken
        )
        {
            ReceptionBatches.Add(pages.Select(page => page.MessageId).ToArray());
            return Task.FromResult(
                pages
                    .SelectMany(
                        (page, index) =>
                            Receptions
                                .Where(row =>
                                    row.MessageId == page.MessageId
                                    && (
                                        page.AfterTime is null
                                        || row.ArrivedAt < page.AfterTime.Value
                                    )
                                )
                                .Take(page.Limit)
                                .Select(row => new ReceptionPageSliceRow(
                                    index,
                                    row.Id,
                                    row.ArrivedAt
                                ))
                    )
                    .ToImmutableArray()
            );
        }

        public Task<ImmutableArray<ReceptionCountRow>> ReadReceptionCountsAsync(
            IReadOnlyList<Guid> messageIds,
            CancellationToken cancellationToken
        )
        {
            CountBatches.Add([.. messageIds]);
            return Task.FromResult(
                Receptions
                    .Where(row => messageIds.Contains(row.MessageId))
                    .GroupBy(row => row.MessageId)
                    .Select(rows => new ReceptionCountRow(rows.Key, rows.LongCount()))
                    .ToImmutableArray()
            );
        }
    }

    private class ReceptionReads : IReceptionReadManager
    {
        public ImmutableArray<ReadReceptionResult> Receptions { get; init; } = [];
        public List<Guid[]> Batches { get; } = [];

        public Task<ImmutableArray<ReadReceptionResult>> ReadReceptionsByIdAsync(
            IReadOnlyList<Guid> ids,
            CancellationToken cancellationToken
        )
        {
            Batches.Add([.. ids]);
            return Task.FromResult(
                Receptions.Where(row => ids.Contains(row.Id)).ToImmutableArray()
            );
        }

        public Task<Funcky.Monads.Either<
            IReceptionReadManager.ReadPathAssessmentError,
            Funcky.Monads.Option<IReceptionReadManager.ReadPathAssessmentResult>
        >> ReadPathAssessmentAsync(Guid receptionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
