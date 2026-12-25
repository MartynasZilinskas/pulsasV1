using System.Diagnostics;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Worker.ApiService.Configuration;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Mesh_channels_read_real_projected_messages_and_direct_receptions()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        var configuration = PacketConfiguration.Read(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?> { ["chat:hashtags:0"] = "#channels-test" }
                )
                .Build()
        );
        var configured = Assert.Single(configuration.Channels);
        var channelId = Guid.CreateVersion7();
        var privateId = Guid.CreateVersion7();
        var emptyId = Guid.CreateVersion7();
        var orphanId = Guid.CreateVersion7();
        await using (var setup = database.CreateDbContext())
        {
            setup.Channels.AddRange(
                new Channel
                {
                    Id = channelId,
                    Name = configured.Name,
                    Kind = configured.Kind,
                    Active = true,
                    Public = true,
                },
                new Channel
                {
                    Id = privateId,
                    Name = "private",
                    Kind = ChannelKind.ExplicitKey,
                    ConfigurationId = "private-test",
                    Active = true,
                    Public = false,
                },
                new Channel
                {
                    Id = emptyId,
                    Name = "#empty",
                    Kind = ChannelKind.Hashtag,
                    Active = false,
                    Public = true,
                }
            );
            setup.ChatMessages.Add(
                new ChatMessage
                {
                    Id = orphanId,
                    ChannelId = channelId,
                    Text = "orphan excluded from reads",
                    SentAt = Instant.FromUnixTimeSeconds(300),
                }
            );
            await setup.SaveChangesAsync(token);
        }
        using var observer = AdvertSigningKey.Generate();
        using var key = configured.CreateKey();
        var payload = GroupTextCodec
            .Encode(new(100, "real channel test", 0), key)
            .Match(
                left: error => throw new InvalidOperationException(error.ToString()),
                right: value => value
            );
        var firstRaw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, path: [0x11])
        );
        var otherRaw = PacketCodec.Encode(
            PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload, path: [0x11, 0x22])
        );
        var at = DateTimeOffset.UtcNow;
        at = at.AddTicks(-(at.Ticks % 10));
        var firstReception = await ReceiveAndProcessAsync(database, observer, firstRaw, at, token);
        var secondReception = await ReceiveAndProcessAsync(
            database,
            observer,
            firstRaw,
            at.AddSeconds(1),
            token
        );
        var thirdReception = await ReceiveAndProcessAsync(
            database,
            observer,
            otherRaw,
            at.AddSeconds(2),
            token
        );
        var olderPayload = GroupTextCodec
            .Encode(new(200, "earlier-arriving message", 0), key)
            .Match(
                left: error => throw new InvalidOperationException(error.ToString()),
                right: value => value
            );
        var olderReception = await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(
                PacketCodec.Create(RouteType.Flood, PacketType.GroupText, olderPayload)
            ),
            at.AddSeconds(-1),
            token
        );
        Guid firstPacket;
        await using (var project = database.CreateDbContext())
        {
            firstPacket = await project
                .MeshPacketReceptions.Where(row => row.Id == firstReception)
                .Select(row => row.PacketId!.Value)
                .SingleAsync(token);
            await using var transaction = await project.Database.BeginTransactionAsync(token);
            foreach (
                var receptionId in new[]
                {
                    firstReception,
                    secondReception,
                    thirdReception,
                    olderReception,
                }
            )
            {
                var result = await new GroupTextManager(
                    project,
                    configuration.Channels,
                    SystemClock.Instance
                ).ProcessGroupTextAsync(new(receptionId), token);
                result.Switch(
                    left: error => Assert.Fail($"Expected successful projection, got {error}."),
                    right: _ => { }
                );
            }
            await transaction.CommitAsync(token);
        }

        var commands = new TrafficReadInterceptor();
        var queryReads = new MeshChannelReadManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(commands))
        );
        var directHistory = await queryReads.ReadMessagesAsync(
            [new(channelId, 21, null, null), new(emptyId, 21, null, null)],
            token
        );
        Assert.Equal(2, directHistory.Length);
        Assert.Equal(1, commands.Count);
        var newestRow = directHistory[0].Message;
        var beforePaging = commands.Count;
        var batchedHistory = await queryReads.ReadMessagesAsync(
            [
                new(channelId, 1, null, null),
                new(channelId, 2, newestRow.FirstArrivedAt, newestRow.Id),
                new(emptyId, 1, null, null),
            ],
            token
        );
        Assert.Equal(1, commands.Count - beforePaging);
        Assert.Equal(
            newestRow.Id,
            Assert.Single(batchedHistory.Where(row => row.PageIndex == 0)).Message.Id
        );
        Assert.Equal(
            "earlier-arriving message",
            Assert.Single(batchedHistory.Where(row => row.PageIndex == 1)).Message.Text
        );
        Assert.DoesNotContain(batchedHistory, row => row.PageIndex == 2);
        var beforeReceptions = commands.Count;
        var latest = new ReceptionPage(newestRow.Id, 1, null, null, false);
        var seek = new ReceptionPage(
            newestRow.Id,
            2,
            Instant.FromDateTimeOffset(at.AddSeconds(2)),
            thirdReception,
            false
        );
        var other = new ReceptionPage(directHistory[1].Message.Id, 2, null, null, false);
        var batchReceptions = await queryReads.ReadReceptionsAsync([latest, seek, other], token);
        Assert.Equal(1, commands.Count - beforeReceptions);
        Assert.All(batchReceptions.Values, page => Assert.Null(page.TotalCount.ToNullable()));
        Assert.Equal(thirdReception, Assert.Single(batchReceptions[latest].Receptions).Id);
        Assert.Equal(
            new[] { secondReception, firstReception },
            batchReceptions[seek].Receptions.Select(row => row.Id)
        );
        Assert.Equal(olderReception, Assert.Single(batchReceptions[other].Receptions).Id);

        var counted = latest with { IncludeTotalCount = true };
        var countedSeek = seek with { IncludeTotalCount = true };
        var orphan = new ReceptionPage(orphanId, 2, null, null, true);
        var beforeCounts = commands.Count;
        // Change channel visibility after the page acquired its snapshot, before the count reads.
        commands.BeforeRead = async (number, cancellationToken) =>
        {
            if (number == beforeCounts + 2)
            {
                await using var writer = database.CreateDbContext();
                Assert.Equal(
                    1,
                    await writer
                        .Channels.Where(row => row.Id == channelId)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(row => row.Active, false),
                            cancellationToken
                        )
                );
            }
        };
        var counts = await queryReads.ReadReceptionsAsync(
            [counted, countedSeek, other, orphan],
            token
        );
        commands.BeforeRead = null;
        Assert.Equal(2, commands.Count - beforeCounts);
        Assert.Equal(thirdReception, Assert.Single(counts[counted].Receptions).Id);
        Assert.Equal(3L, counts[counted].TotalCount.ToNullable());
        Assert.Equal(3L, counts[countedSeek].TotalCount.ToNullable());
        Assert.Empty(counts[orphan].Receptions);
        Assert.Equal(0L, counts[orphan].TotalCount.ToNullable());
        Assert.Null(counts[other].TotalCount.ToNullable());
        var fresh = (await queryReads.ReadReceptionsAsync([counted], token))[counted];
        Assert.Empty(fresh.Receptions);
        Assert.Equal(0L, fresh.TotalCount.ToNullable());

        // Restore the fixture for the existing GraphQL, visibility, and tie-break checks below.
        await using (var writer = database.CreateDbContext())
        {
            Assert.Equal(
                1,
                await writer
                    .Channels.Where(row => row.Id == channelId)
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(row => row.Active, true),
                        token
                    )
            );
        }

        var sql = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var gateway = BuildTrafficGateway(
            database,
            new TrafficReadInterceptor(command => sql.Enqueue(command.CommandText))
        );
        gateway.Urls.Add("http://127.0.0.1:0");
        await gateway.StartAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway.Urls.Single()),
        };
        const string query = """
            query($id: ID!, $private: ID!, $empty: ID!) {
              meshChannels(first: 20) { edges { node { id name kind latestMessage { id } } } pageInfo { hasNextPage } }
              meshChannelById(id: $id) { ... on MeshChannel {
                id
                preview: messages(first: 20) { edges { node { id } } }
                messages(first: 20) { edges { node {
                  id text claimedSenderName sentAt firstArrivedAt lastArrivedAt hearings: receptionCount
                  firstPacket { id routeType pathHops { prefix } }
                  receptions(first: 1) { totalCount edges { cursor node { id arrivedAt observer { id publicKey } packet { __typename ... on MeshPacket { id } } } } pageInfo { hasNextPage endCursor } }
                } } }
              } }
              hidden: meshChannelById(id: $private) { __typename }
              empty: meshChannelById(id: $empty) { __typename ... on MeshChannel { latestMessage { id } messages { edges { node { id } } } } }
            }
            """;
        var data = await PostChannelQueryAsync(
            client,
            query,
            new
            {
                id = channelId,
                @private = privateId,
                empty = emptyId,
            },
            token
        );
        Assert.Single(data.GetProperty("meshChannels").GetProperty("edges").EnumerateArray());
        Assert.Equal(
            "MeshChannelNotFoundError",
            data.GetProperty("hidden").GetProperty("__typename").GetString()
        );
        Assert.Equal(
            "MeshChannelNotFoundError",
            data.GetProperty("empty").GetProperty("__typename").GetString()
        );
        var message = data.GetProperty("meshChannelById")
            .GetProperty("messages")
            .GetProperty("edges")[0]
            .GetProperty("node");
        Assert.Equal(
            2,
            data.GetProperty("meshChannelById")
                .GetProperty("messages")
                .GetProperty("edges")
                .GetArrayLength()
        );
        Assert.Equal(
            "earlier-arriving message",
            data.GetProperty("meshChannelById")
                .GetProperty("messages")
                .GetProperty("edges")[1]
                .GetProperty("node")
                .GetProperty("text")
                .GetString()
        );
        Assert.Equal("real channel test", message.GetProperty("text").GetString());
        Assert.Equal(3, message.GetProperty("hearings").GetInt64());
        Assert.Equal(firstPacket, message.GetProperty("firstPacket").GetProperty("id").GetGuid());
        Assert.Equal(
            Instant.FromDateTimeOffset(at).ToString(),
            Instant
                .FromDateTimeOffset(
                    DateTimeOffset.Parse(message.GetProperty("firstArrivedAt").GetString()!)
                )
                .ToString()
        );
        Assert.Equal(3, message.GetProperty("receptions").GetProperty("totalCount").GetInt64());
        Assert.Equal(
            Instant.FromDateTimeOffset(at.AddSeconds(2)),
            Instant.FromDateTimeOffset(
                DateTimeOffset.Parse(message.GetProperty("lastArrivedAt").GetString()!)
            )
        );
        Assert.Equal(
            Instant.FromUnixTimeSeconds(100),
            Instant.FromDateTimeOffset(
                DateTimeOffset.Parse(message.GetProperty("sentAt").GetString()!)
            )
        );
        Assert.True(
            message
                .GetProperty("receptions")
                .GetProperty("pageInfo")
                .GetProperty("hasNextPage")
                .GetBoolean()
        );
        var messageId = message.GetProperty("id").GetGuid();
        Assert.Equal(
            messageId,
            data.GetProperty("meshChannelById")
                .GetProperty("preview")
                .GetProperty("edges")[0]
                .GetProperty("node")
                .GetProperty("id")
                .GetGuid()
        );
        var traversal = await PostChannelQueryAsync(
            client,
            """
            query($id: ID!) {
              meshChannelMessageById(id: $id) { ... on MeshChannelMessage {
                packetPayload {
                  id packetCount receptionCount firstPacket { id }
                  packets(first: 1) { edges { node {
                    routeType pathHops { prefix }
                    receptions(first: 1) { edges { node { observer { id } } } }
                  } } }
                }
              } }
            }
            """,
            new { id = messageId },
            token
        );
        var sharedPayload = traversal
            .GetProperty("meshChannelMessageById")
            .GetProperty("packetPayload");
        Assert.Equal(newestRow.PacketPayloadId, sharedPayload.GetProperty("id").GetGuid());
        Assert.Equal(2L, sharedPayload.GetProperty("packetCount").GetInt64());
        Assert.Equal(3L, sharedPayload.GetProperty("receptionCount").GetInt64());
        Assert.Equal(
            firstPacket,
            sharedPayload.GetProperty("firstPacket").GetProperty("id").GetGuid()
        );
        var variant = Assert
            .Single(sharedPayload.GetProperty("packets").GetProperty("edges").EnumerateArray())
            .GetProperty("node");
        Assert.Equal("FLOOD", variant.GetProperty("routeType").GetString());
        var reception = Assert
            .Single(variant.GetProperty("receptions").GetProperty("edges").EnumerateArray())
            .GetProperty("node");
        Assert.NotEqual(Guid.Empty, reception.GetProperty("observer").GetProperty("id").GetGuid());
        Assert.Empty(
            await new MeshChannelReadManager(database).ReadPublicMessagesByIdAsync(
                [orphanId],
                token
            )
        );
        await using (var retained = database.CreateDbContext())
        {
            Assert.True(
                await retained.ChatMessages.AnyAsync(row => row.Id == orphanId, token),
                "Read filtering must not claim deferred lifecycle deletion."
            );
        }
        const string historyPageQuery = """
            query($id: ID!, $after: Cursor) { meshChannelById(id: $id) { ... on MeshChannel {
              messages(first: 1, after: $after) { edges { cursor node { id text } } pageInfo { hasNextPage endCursor } }
            } } }
            """;
        var newestHistory = await PostChannelQueryAsync(
            client,
            historyPageQuery,
            new { id = channelId, after = (string?)null },
            token
        );
        var newestPage = newestHistory.GetProperty("meshChannelById").GetProperty("messages");
        Assert.True(newestPage.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        await using (var visibility = database.CreateDbContext())
        {
            await visibility
                .Channels.Where(row => row.Id == emptyId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Active, true), token);
        }
        var wrongParent = await PostGraphqlQueryAsync(
            client,
            historyPageQuery,
            new
            {
                id = emptyId,
                after = newestPage.GetProperty("pageInfo").GetProperty("endCursor").GetString(),
            },
            token
        );
        Assert.True(wrongParent.TryGetProperty("errors", out _));
        var olderHistory = await PostChannelQueryAsync(
            client,
            historyPageQuery,
            new
            {
                id = channelId,
                after = newestPage.GetProperty("pageInfo").GetProperty("endCursor").GetString(),
            },
            token
        );
        Assert.Equal(
            "earlier-arriving message",
            olderHistory
                .GetProperty("meshChannelById")
                .GetProperty("messages")
                .GetProperty("edges")[0]
                .GetProperty("node")
                .GetProperty("text")
                .GetString()
        );
        const string receptionQuery = """
            query($id: ID!, $after: Cursor) { meshChannelMessageById(id: $id) { ... on MeshChannelMessage {
              receptions(first: 2, after: $after) { totalCount edges { cursor node { id } } pageInfo { hasNextPage endCursor } }
            } } }
            """;
        var older = await PostChannelQueryAsync(
            client,
            receptionQuery,
            new
            {
                id = messageId,
                after = message
                    .GetProperty("receptions")
                    .GetProperty("pageInfo")
                    .GetProperty("endCursor")
                    .GetString(),
            },
            token
        );
        var receptions = older.GetProperty("meshChannelMessageById").GetProperty("receptions");
        Assert.Equal(3, receptions.GetProperty("totalCount").GetInt64());
        Assert.Equal(2, receptions.GetProperty("edges").GetArrayLength());
        Assert.False(receptions.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var exhausted = await PostChannelQueryAsync(
            client,
            receptionQuery,
            new
            {
                id = messageId,
                after = receptions.GetProperty("pageInfo").GetProperty("endCursor").GetString(),
            },
            token
        );
        var exhaustedReceptions = exhausted
            .GetProperty("meshChannelMessageById")
            .GetProperty("receptions");
        Assert.Equal(3, exhaustedReceptions.GetProperty("totalCount").GetInt64());
        Assert.Equal(0, exhaustedReceptions.GetProperty("edges").GetArrayLength());

        sql.Clear();
        var uncounted = await PostChannelQueryAsync(
            client,
            """
            query($id: ID!) { meshChannelById(id: $id) { ... on MeshChannel {
              messages(first: 20) { edges { node {
                receptions(first: 1) { edges { node { id observer { publicKey } } } }
              } } }
            } } }
            """,
            new { id = channelId },
            token
        );
        Assert.Equal(
            2,
            uncounted
                .GetProperty("meshChannelById")
                .GetProperty("messages")
                .GetProperty("edges")
                .GetArrayLength()
        );
        Assert.DoesNotContain(sql, command =>
            command.Contains("count(", StringComparison.OrdinalIgnoreCase)
        );
        Assert.Single(sql, command => command.Contains("UNION ALL", StringComparison.Ordinal));
        Assert.Equal(3, sql.Count); // Channel lookup, message page, reception page; no hydration read.

        // Exercise the exact directory/history query shapes used by the Web hooks.
        var webData = await PostChannelQueryAsync(
            client,
            """
            query ChannelMessages($id: ID!, $after: Cursor) { meshChannelById(id: $id) { __typename ... on MeshChannel {
              id name kind latestMessage { firstArrivedAt }
              messages(first: 20, after: $after) { edges { node { id text claimedSenderName sentAt firstArrivedAt lastArrivedAt
                firstPacket { id shortHash routeType pathPrefixWidth pathHops { prefix } payload { type } }
                receptions(first: 1) { totalCount }
              } } pageInfo { hasNextPage endCursor } }
            } } }
            """,
            new { id = channelId, after = (string?)null },
            token
        );
        Assert.Equal(
            "MeshChannel",
            webData.GetProperty("meshChannelById").GetProperty("__typename").GetString()
        );
        var webMessage = Assert.Single(
            webData
                .GetProperty("meshChannelById")
                .GetProperty("messages")
                .GetProperty("edges")
                .EnumerateArray()
                .Select(edge => edge.GetProperty("node")),
            node => node.GetProperty("id").GetGuid() == messageId
        );
        Assert.Equal(3, webMessage.GetProperty("receptions").GetProperty("totalCount").GetInt64());
        const string backlinkQuery = """
            query($id: ID!) { meshPacketById(id: $id) { ... on MeshPacket {
              payload { ... on GroupTextPayload { chatMessage { id channel { id } } } }
            } } }
            """;
        var publicBacklink = await PostChannelQueryAsync(
            client,
            backlinkQuery,
            new { id = firstPacket },
            token
        );
        var linkedMessage = publicBacklink
            .GetProperty("meshPacketById")
            .GetProperty("payload")
            .GetProperty("chatMessage");
        Assert.Equal(messageId, linkedMessage.GetProperty("id").GetGuid());
        Assert.Equal(channelId, linkedMessage.GetProperty("channel").GetProperty("id").GetGuid());
        await using (var visibility = database.CreateDbContext())
        {
            await visibility
                .Channels.Where(row => row.Id == channelId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.Active, false),
                    token
                );
        }
        var inactiveBacklink = await PostChannelQueryAsync(
            client,
            backlinkQuery,
            new { id = firstPacket },
            token
        );
        Assert.Equal(
            JsonValueKind.Null,
            inactiveBacklink
                .GetProperty("meshPacketById")
                .GetProperty("payload")
                .GetProperty("chatMessage")
                .ValueKind
        );
        await using (var visibility = database.CreateDbContext())
        {
            await visibility
                .Channels.Where(row => row.Id == channelId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Active, true), token);
            await visibility
                .ChatMessages.Where(row => row.Id == messageId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.ChannelId, privateId),
                    token
                );
        }
        var hiddenMessage = await PostChannelQueryAsync(
            client,
            """
            query($channel: ID!, $message: ID!) {
              meshChannelById(id: $channel) { __typename }
              meshChannelMessageById(id: $message) { __typename }
            }
            """,
            new { channel = privateId, message = messageId },
            token
        );
        Assert.Equal(
            "MeshChannelNotFoundError",
            hiddenMessage.GetProperty("meshChannelById").GetProperty("__typename").GetString()
        );
        Assert.Equal(
            "MeshChannelMessageNotFoundError",
            hiddenMessage
                .GetProperty("meshChannelMessageById")
                .GetProperty("__typename")
                .GetString()
        );
        var privateBacklink = await PostChannelQueryAsync(
            client,
            backlinkQuery,
            new { id = firstPacket },
            token
        );
        Assert.Equal(
            JsonValueKind.Null,
            privateBacklink
                .GetProperty("meshPacketById")
                .GetProperty("payload")
                .GetProperty("chatMessage")
                .ValueKind
        );
        var reads = new MeshChannelReadManager(database);
        Assert.Empty(await reads.ReadPublicMessagesByIdAsync([messageId], token));
        Assert.Empty(await reads.ReadLatestMessagesAsync([privateId], token));
        Assert.Empty(await reads.ReadMessagesAsync([new(privateId, 20, null, null)], token));
        var hiddenPages = await reads.ReadReceptionsAsync(
            [new(messageId, 20, null, null, true)],
            token
        );
        var hiddenPage = Assert.Single(hiddenPages).Value;
        Assert.Empty(hiddenPage.Receptions);
        Assert.Equal(0L, hiddenPage.TotalCount.ToNullable());
        await using (var visibility = database.CreateDbContext())
        {
            await visibility
                .ChatMessages.Where(row => row.Id == messageId)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.ChannelId, channelId),
                    token
                );
        }
        if (Environment.GetEnvironmentVariable("PULSAS_CHANNEL_WEB_SMOKE") == "1")
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Pulsas.slnx")))
            {
                root = root.Parent;
            }
            Assert.NotNull(root);
            using var browser = new Process
            {
                StartInfo = new ProcessStartInfo("node")
                {
                    WorkingDirectory = Path.Combine(root.FullName, "projects/Web"),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList =
                    {
                        "tests/channels-live-smoke.mjs",
                        gateway.Urls.Single().TrimEnd('/'),
                        channelId.ToString(),
                    },
                },
            };
            browser.Start();
            var output = browser.StandardOutput.ReadToEndAsync(token);
            var errors = browser.StandardError.ReadToEndAsync(token);
            try
            {
                await browser.WaitForExitAsync(token);
            }
            finally
            {
                if (!browser.HasExited)
                {
                    browser.Kill(entireProcessTree: true);
                    await browser.WaitForExitAsync(CancellationToken.None);
                }
            }
            Assert.True(browser.ExitCode == 0, await output + await errors);
        }
        await gateway.StopAsync(token);

        await MeasureMessagePageBatchesAsync(database, channelId, emptyId, directHistory, token);

        Guid tiedPacket;
        await using (var ties = database.CreateDbContext())
        {
            tiedPacket = await ties
                .MeshPacketReceptions.Where(row => row.Id == thirdReception)
                .Select(row => row.PacketId!.Value)
                .SingleAsync(token);
            var firstArrival = newestRow.FirstArrivedAt;
            await ties
                .MeshPacketReceptions.Where(row =>
                    row.Id == thirdReception || row.Id == olderReception
                )
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.ArrivedAt, firstArrival),
                    token
                );
        }

        var sameArrival = new[]
        {
            newestRow with
            {
                FirstPacketId = firstPacket.CompareTo(tiedPacket) < 0 ? firstPacket : tiedPacket,
                LastArrivedAt = Instant.FromDateTimeOffset(at.AddSeconds(1)),
            },
            directHistory[1].Message with
            {
                FirstArrivedAt = newestRow.FirstArrivedAt,
                LastArrivedAt = newestRow.FirstArrivedAt,
            },
        }
            .OrderByDescending(row => row.Id)
            .ToArray();
        var lookup = new TrafficReadInterceptor(command =>
        {
            // The first-arrival window must not rank unrelated messages.
            Assert.Matches(
                """(?s)ROW_NUMBER\(\).*?WHERE [^)]*"ChatMessageId" = ANY""",
                command.CommandText
            );
        });
        var byId = new MeshChannelReadManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(lookup))
        );
        Assert.Equal(
            sameArrival,
            (
                await byId.ReadPublicMessagesByIdAsync(
                    [sameArrival[0].Id, sameArrival[1].Id, orphanId],
                    token
                )
            ).OrderByDescending(row => row.Id)
        );
        Assert.Equal(1, lookup.Count);
        Assert.Equal(
            sameArrival[0],
            Assert.Single(await reads.ReadLatestMessagesAsync([channelId, emptyId], token))
        );
        var tiedPages = await reads.ReadMessagesAsync(
            [
                new(channelId, 1, null, null),
                new(channelId, 2, sameArrival[0].FirstArrivedAt, sameArrival[0].Id),
            ],
            token
        );
        Assert.Equal(sameArrival, tiedPages.Select(row => row.Message));
        Assert.Equal(new[] { 0, 1 }, tiedPages.Select(row => row.PageIndex));
    }

    private async Task MeasureMessagePageBatchesAsync(
        TestDatabase database,
        Guid channelId,
        Guid emptyId,
        IReadOnlyList<IMeshChannelReadManager.MessagePageRow> history,
        CancellationToken cancellationToken
    )
    {
        var sqlLength = 0;
        var sqlDuration = TimeSpan.Zero;
        var commands = new TrafficReadInterceptor(
            command => sqlLength = command.CommandText.Length,
            duration => sqlDuration = duration
        );
        var reads = new MeshChannelReadManager(
            new ChannelReadTestFactory(() => database.CreateDbContext(commands))
        );
        var newest = history[0].Message;
        var older = history[1].Message;
        foreach (var size in new[] { 1, 8, 32 })
        {
            var requests = Enumerable
                .Range(0, size)
                .Select(index =>
                    (index % 4) switch
                    {
                        0 => new IMeshChannelReadManager.MessagePage(
                            channelId,
                            index + 1,
                            null,
                            null
                        ),
                        1 => new(channelId, index + 1, newest.FirstArrivedAt, newest.Id),
                        2 => new(emptyId, index + 1, null, null),
                        _ => new(channelId, index + 1, older.FirstArrivedAt, older.Id),
                    }
                )
                .ToArray();
            foreach (var run in new[] { "first", "repeat" })
            {
                var previous = commands.Count;
                var stopwatch = Stopwatch.StartNew();
                var rows = await reads.ReadMessagesAsync(requests, cancellationToken);
                stopwatch.Stop();
                Assert.Equal(1, commands.Count - previous);
                for (var index = 0; index < size; index++)
                {
                    var expected = (index % 4) switch
                    {
                        0 when index == 0 => new[] { newest },
                        0 => [newest, older],
                        1 => [older],
                        _ => [],
                    };
                    Assert.Equal(
                        expected,
                        rows.Where(row => row.PageIndex == index).Select(row => row.Message)
                    );
                }
                output.WriteLine(
                    $"Message page batch {size} ({run}): 1 command, {sqlLength} SQL chars, "
                        + $"{sqlDuration.TotalMilliseconds:F2} ms command, {stopwatch.Elapsed.TotalMilliseconds:F2} ms total."
                );
            }
        }
    }

    private static async Task<JsonElement> PostChannelQueryAsync(
        HttpClient client,
        string query,
        object variables,
        CancellationToken cancellationToken
    )
    {
        var result = await PostGraphqlQueryAsync(client, query, variables, cancellationToken);
        Assert.False(result.TryGetProperty("errors", out _), result.ToString());
        return result.GetProperty("data");
    }

    private class ChannelReadTestFactory(Func<TrackingDbContext> create)
        : IDbContextFactory<TrackingDbContext>
    {
        public TrackingDbContext CreateDbContext() => create();
    }
}
