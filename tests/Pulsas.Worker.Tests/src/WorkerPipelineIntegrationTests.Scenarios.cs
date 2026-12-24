using System.Diagnostics;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Reports;
using Pulsas.Persistence;
using Pulsas.TrafficGenerator.Simulation;
using Pulsas.Worker.ApiService.Configuration;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class WorkerPipelineIntegrationTests
{
    [Fact]
    public void Development_catalogue_decodes_the_Lithuania_rotation_and_lab_traffic()
    {
        using var settings = (ConfigurationRoot)
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["AspireFixture:LithuaniaChat"] = "true",
                        ["AspireFixture:PublicHashtag"] = "#test",
                        ["AspireFixture:PublicScope"] = "#lt",
                        ["GeographyCatalogue"] = Path.Combine(
                            FindRepositoryRoot(),
                            "geography",
                            "catalogue.json"
                        ),
                    }
                )
                .Build();
        var configuration = PacketConfiguration.Read(settings, isDevelopment: true);
        var matcher = new TransportScopeMatcher(configuration);
        var expected = new Dictionary<string, string?>
        {
            ["Public"] = "#lt",
            ["#lietuva"] = "#lt",
            ["#test"] = "#lt",
            ["#bot"] = "#lt",
            ["#emergency"] = "#lt",
            ["#iranga"] = "#lt",
            ["#hamradio"] = "#lt",
            ["#eu"] = "#eu",
            ["#baltics"] = "#eu",
            ["#wardriving"] = null,
            ["#testing"] = "#kun",
            ["#rytu-lietuva"] = "#vno",
            ["#pietu-lietuva"] = "#kun",
            ["#vakaru-lietuva"] = "#plq",
            ["#siaures-lietuva"] = "#sqq",
            ["#vilnius"] = "#va",
            ["#kaunas"] = "#ka",
            ["#klaipeda"] = "#la",
            ["#siauliai"] = "#sa",
            ["#panevezys"] = "#pa",
            ["#utena"] = "#ua",
            ["#alytus"] = "#aa",
            ["#marijampole"] = "#ma",
            ["#taurage"] = "#ta",
            ["#telsiai"] = "#ea",
        };
        Assert.Equal(
            expected.Keys.Append("#pulsas-lab").Order(),
            configuration.Channels.Select(c => c.Name).Order()
        );
        var lab = configuration.Channels.Single(c => c.Name == "#pulsas-lab");
        using var labKey = lab.CreateKey();
        var example = ConversationPackets.Message(6);
        var labPacket = ConversationPackets.Chat(
            example.Channel,
            example.Scope,
            "Jonas",
            example.Text,
            DateTimeOffset.UnixEpoch.AddDays(1),
            2
        );
        Assert.Equal("#lab", matcher.MatchPublicScope(labPacket).ToNullable());
        Assert.True(
            GroupTextCodec
                .Decode(labPacket.Payload.AsSpan(), labKey)
                .Match(left: _ => false, right: message => message.Text == $"Jonas: {example.Text}")
        );
        using var scenario = new NetworkScenario(new());
        var start = DateTimeOffset.Parse("2026-11-02T10:00:00Z");
        var packets = scenario
            .Schedule(start, CancellationToken.None)
            .Select(r =>
            {
                Assert.True(PacketCodec.TryDecode(Convert.FromHexString(r.Raw), out var frame));
                return frame;
            })
            .Where(p => p.PacketType == PacketType.GroupText)
            .DistinctBy(p => Convert.ToHexString(p.Payload.AsSpan()))
            .ToArray();
        var messages = new HashSet<string>();
        foreach (var channel in configuration.Channels.Where(c => c != lab))
        {
            using var key = channel.CreateKey();
            var chats = packets.Where(p => p.Payload[0] == key.ChannelHash).ToArray();
            Assert.NotEmpty(chats);
            foreach (var packet in chats)
            {
                var text = GroupTextCodec
                    .Decode(packet.Payload.AsSpan(), key)
                    .Match(
                        left: error =>
                            throw new InvalidOperationException($"{channel.Name}: {error}"),
                        right: message => message.Text
                    );
                Assert.True(messages.Add(text), text);
                Assert.Equal(expected[channel.Name], matcher.MatchPublicScope(packet).ToNullable());
                Assert.Equal(
                    expected[channel.Name] is null ? RouteType.Flood : RouteType.TransportFlood,
                    packet.RouteType
                );
            }
        }
        Assert.Equal(30, messages.Count);
    }

    private static async Task CheckBrowserAsync(
        string root,
        string scratch,
        string gateway,
        Uri generator,
        string scenario,
        CancellationToken cancellationToken
    )
    {
        var info = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.Combine(root, "projects/Web"),
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.Environment.Clear();
        info.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        info.Environment["TMPDIR"] = scratch;
        info.Environment["HOME"] = scratch;
        info.ArgumentList.Add("tests/simulator-live-smoke.mjs");
        info.ArgumentList.Add(gateway);
        info.ArgumentList.Add(generator.GetLeftPart(UriPartial.Authority));
        info.ArgumentList.Add(scenario);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            Assert.True(process.ExitCode == 0, await errors + await output);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task CheckScenarioAsync(
        string scenario,
        TrackingDbContext db,
        string gateway,
        long count,
        CancellationToken cancellationToken
    )
    {
        Assert.False(await db.Observers.AnyAsync(o => o.LastOnlineAt != null, cancellationToken));
        Assert.False(await db.Brokers.AnyAsync(o => o.LastOnlineAt != null, cancellationToken));
        var contents = await db.PacketContents.AsNoTracking().ToListAsync(cancellationToken);
        var packets = await db.MeshPackets.AsNoTracking().ToListAsync(cancellationToken);
        var receptions = await db
            .MeshPacketReceptions.AsNoTracking()
            .ToListAsync(cancellationToken);
        Console.WriteLine(
            $"{scenario}: publications={count}, stored={receptions.Count}, packets={packets.Count}, payloads={contents.Count}; {string.Join(", ", contents.GroupBy(c => c.Type).Select(g => $"{g.Key}={g.Count()}"))}"
        );
        if (scenario == "Faults")
        {
            Assert.Equal(26, count);
            Assert.Equal(22, receptions.Count);
            Assert.All(await db.MeshNodes.ToArrayAsync(cancellationToken), node =>
                Assert.Null(node.AdvertMetadataTimestamp)
            );
            Assert.All(contents, c => Assert.Null(c.VerifiedAdvertKey));
            Assert.Contains(contents, c => c.AdvertRejection == "InvalidSignature");
            Assert.Contains(contents, c => c.PayloadVersion == 1 && c.PayloadFacts?.Advert == null);
            // The one-byte MULTIPART header survives; its truncated inner ACK does not.
            Assert.Contains(contents, c =>
                c.Type == PacketType.Multipart
                && c.PayloadFacts?.Multipart
                    is { Remaining: 0, PayloadType: (int)PacketType.Ack, ChecksumHex: null }
            );
            Assert.Equal(2, receptions.Count(r => r.DecodeError == "invalid_hex"));
            Assert.Equal(
                2,
                receptions.Count(r =>
                    r.DecodeError?.StartsWith("malformed:", StringComparison.Ordinal) == true
                )
            );
            Assert.Equal(2, receptions.Count(r => r.Signal is { Rssi: null, Snr: null }));
            Assert.Equal(
                2,
                receptions.Count(r => r.ReportTimestamp.Status == ReportTimestampStatus.Invalid)
            );
            Assert.All(receptions.GroupBy(r => r.ObserverId), g => Assert.Equal(11, g.Count()));
            var ordered = receptions
                .Where(r => r.ReportTimestamp.Status == ReportTimestampStatus.Parsed)
                .OrderBy(r => r.ArrivedAt)
                .Select(r => DateTimeOffset.Parse(r.ReportTimestamp.Claim!))
                .ToArray();
            Assert.Contains(ordered.Zip(ordered.Skip(1)), p => p.First > p.Second);
            return;
        }
        Assert.Equal(count, receptions.Count);
        if (scenario is "Outages" or "Peers" or "KaunasV2" or "Lithuania")
        {
            // Compare the committed publisher claims and exact frames, not wall-clock arrival order.
            var start = DateTimeOffset.Parse("2026-11-02T10:00:00Z");
            using var run = new NetworkScenario(
                new()
                {
                    Scenario = scenario,
                    StartAt = start,
                    Rounds = scenario switch
                    {
                        "Peers" => 13,
                        "KaunasV2" => 29,
                        _ => 12,
                    },
                }
            );
            var identities = run.Observers;
            var keys = await db.Observers.ToDictionaryAsync(
                o => o.Id,
                o => Convert.ToHexStringLower(o.PublicKey),
                cancellationToken
            );
            var expected = run.Schedule(start, cancellationToken)
                .Where(r => r.Status == null)
                .Select(r =>
                    (identities[r.ObserverIndex].PublicKey, r.Raw, r.Timestamp, r.Rssi, r.Snr)
                );
            var actual = receptions.Select(r =>
                (
                    keys[r.ObserverId],
                    Convert.ToHexStringLower(r.RawPacket!),
                    (DateTimeOffset?)DateTimeOffset.Parse(r.ReportTimestamp.Claim!),
                    r.Signal.Rssi,
                    r.Signal.Snr
                )
            );
            Assert.Equal(expected.Order(), actual.Order());
        }
        if (scenario == "Busy")
        {
            Assert.Equal(16, receptions.DistinctBy(r => r.ObserverId).Count());
            Assert.Contains(contents, c => c.Type == PacketType.Request);
            Assert.Contains(contents, c => c.Type == PacketType.Control);
            Assert.Contains(contents, c => c.Type == PacketType.GroupText);
        }
        if (scenario is "Regional" or "Partition" or "LongLink" or "Lithuania")
        {
            Assert.Equal(
                new[] { "KUN", "PLQ", "SQQ", "VNO" },
                receptions.Select(r => r.RegionCode).Distinct().Order()
            );
            Assert.Equal(
                scenario == "Lithuania" ? 6 : 2,
                receptions.Where(r => r.RegionCode == "SQQ").DistinctBy(r => r.ObserverId).Count()
            );
            Assert.All(receptions.GroupBy(r => r.ObserverId), group =>
                Assert.Single(group.Select(r => r.RegionCode).Distinct())
            );
        }
        Assert.All(receptions, r =>
        {
            Assert.NotNull(r.PacketId);
            Assert.Null(r.HeardAt);
            Assert.NotNull(r.Signal.Rssi);
            Assert.NotNull(r.Signal.Snr);
        });
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri(gateway),
        };
        const string query = """
            query Scenario($after: Cursor) { meshPacketReceptions(first: 50, after: $after) {
              pageInfo { endCursor hasNextPage }
              edges { node { id observer { publicKey matchingNode { publicKey role } } packet { ... on MeshPacket {
                payload { __typename
                  ... on RequestPayload { destinationHash sourceHash }
                  ... on ResponsePayload { destinationHash sourceHash }
                  ... on PathPayload { destinationHash sourceHash }
                  ... on TextPayload { destinationHash sourceHash }
                  ... on AckPayload { checksumHex }
                  ... on AnonymousRequestPayload { destinationHash publicKey }
                  ... on GroupDataPayload { channelHash }
                  ... on TracePayload { tag flags }
                  ... on ControlPayload { discovery { ... on ControlDiscoveryRequest { tag roleFilter } ... on ControlDiscoveryResponse { tag reportedSnrDb } } }
                  ... on MultipartPayload { remaining payloadType checksumHex }
                }
              } } } }
            } }
            """;
        var nodes = new List<JsonElement>();
        string? after = null;
        do
        {
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new { query, variables = new { after } },
                cancellationToken
            );
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            Assert.False(document.RootElement.TryGetProperty("errors", out _), body);
            var page = document.RootElement.GetProperty("data").GetProperty("meshPacketReceptions");
            nodes.AddRange(
                page.GetProperty("edges")
                    .EnumerateArray()
                    .Select(e => e.GetProperty("node").Clone())
            );
            var info = page.GetProperty("pageInfo");
            after = info.GetProperty("hasNextPage").GetBoolean()
                ? info.GetProperty("endCursor").GetString()
                : null;
        } while (after != null);
        Assert.Equal(
            receptions.Count,
            nodes.Select(n => n.GetProperty("id").GetString()).Distinct().Count()
        );
        var payloads = nodes.Select(n => n.GetProperty("packet").GetProperty("payload")).ToArray();
        if (scenario == "Lithuania")
        {
            Assert.Equal(25, receptions.DistinctBy(r => r.ObserverId).Count());
            Assert.Equal(
                30,
                contents.Count(c => c.Type == PacketType.GroupText && c.ChatMessageId != null)
            );
            using var response = await client.PostAsJsonAsync(
                "/graphql",
                new
                {
                    query = "{ meshNodes(first: 100) { edges { node { name role location { latitude longitude } } } } }",
                },
                cancellationToken
            );
            var result = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(result);
            Assert.False(document.RootElement.TryGetProperty("errors", out _), result);
            var sites = document
                .RootElement.GetProperty("data")
                .GetProperty("meshNodes")
                .GetProperty("edges")
                .EnumerateArray()
                .Select(e => e.GetProperty("node"))
                .ToArray();
            Console.WriteLine($"Lithuania: {sites.Length} mapped nodes");
            Assert.All(sites, n =>
                Assert.Equal(JsonValueKind.Object, n.GetProperty("location").ValueKind)
            );
            foreach (
                var name in new[]
                {
                    "Vilnius",
                    "Kaunas",
                    "Klaipėda",
                    "Šiauliai",
                    "Panevėžys",
                    "Alytus",
                    "Tauragė",
                    "Utena",
                    "Marijampolė",
                    "Telšiai",
                }
            )
            {
                Assert.Contains(sites, n =>
                    n.GetProperty("name").GetString() == name
                    && n.GetProperty("role").GetString() == "REPEATER"
                );
            }
        }
        JsonElement[] Family(string type)
        {
            var family = payloads
                .Where(p => p.GetProperty("__typename").GetString() == type + "Payload")
                .ToArray();
            Assert.NotEmpty(family);
            return family;
        }
        if (scenario == "Peers")
        {
            foreach (var type in new[] { "Request", "Response", "Path", "Text" })
            {
                Assert.All(Family(type), p =>
                {
                    Assert.Equal(2, p.GetProperty("destinationHash").GetString()!.Length);
                    Assert.Equal(2, p.GetProperty("sourceHash").GetString()!.Length);
                });
            }
            Assert.All(Family("Ack"), p =>
                Assert.Equal(8, p.GetProperty("checksumHex").GetString()!.Length)
            );
            Assert.All(Family("AnonymousRequest"), p =>
                Assert.Equal(64, p.GetProperty("publicKey").GetString()!.Length)
            );
            Assert.Contains(packets, p => p.RouteType == RouteType.TransportDirect);
            Assert.Equal(8, contents.Count(c => c.Type == PacketType.Text));
            Assert.Equal(5, contents.Count(c => c.Type == PacketType.Ack));
        }
        if (scenario == "Probes")
        {
            Assert.All(Family("Trace"), p => Assert.True(p.GetProperty("tag").TryGetInt64(out _)));
            Assert.All(packets.Where(p => p.Type == PacketType.Trace), p =>
                Assert.Null(p.PathPrefixes)
            );
            var discoveries = Family("Control").Select(p => p.GetProperty("discovery")).ToArray();
            Assert.Contains(discoveries, p => p.TryGetProperty("roleFilter", out _));
            Assert.Contains(discoveries, p => p.TryGetProperty("reportedSnrDb", out _));
            var acknowledgments = Family("Ack")
                .Select(p => p.GetProperty("checksumHex").GetString())
                .ToArray();
            Assert.All(Family("Multipart"), p =>
            {
                Assert.Equal(1, p.GetProperty("remaining").GetInt32());
                Assert.Equal((int)PacketType.Ack, p.GetProperty("payloadType").GetInt32());
                var checksum = p.GetProperty("checksumHex").GetString();
                Assert.Equal(8, checksum!.Length);
                Assert.Contains(checksum, acknowledgments);
            });
        }
        if (scenario == "Sensors")
        {
            // These are anonymous group datagrams, not reports about the hearing stations.
            Assert.False(await db.DeviceMeasurements.AnyAsync(cancellationToken));
            using var channel = GroupChannelKey.FromHashtag("#test");
            Assert.All(Family("GroupData"), p =>
                Assert.Equal(
                    channel.ChannelHash.ToString("x2"),
                    p.GetProperty("channelHash").GetString()
                )
            );
            Assert.Equal(22, contents.Count);
        }
        if (scenario is "Repeater" or "KaunasV2" or "Kaunas")
        {
            var observers = nodes
                .Select(n => n.GetProperty("observer"))
                .DistinctBy(o => o.GetProperty("publicKey").GetString())
                .ToArray();
            var matched = observers
                .Where(o => o.GetProperty("matchingNode").ValueKind == JsonValueKind.Object)
                .ToArray();
            Assert.All(matched, o =>
                Assert.Equal(
                    o.GetProperty("publicKey").GetString(),
                    o.GetProperty("matchingNode").GetProperty("publicKey").GetString()
                )
            );
            int Matches(string role) =>
                matched.Count(o =>
                    o.GetProperty("matchingNode").GetProperty("role").GetString() == role
                );
            Assert.Equal(1, Matches("REPEATER"));
            if (scenario == "KaunasV2")
            {
                Assert.Equal(4, Matches("ROOM_SERVER"));
                Assert.Equal(1, Matches("CLIENT"));
                using var channel = GroupChannelKey.FromHashtag("#test");
                var chats = contents.Where(c => c.Type == PacketType.GroupText).ToArray();
                Assert.Contains(chats, c => c.ChatMessageId != null);
                Assert.Contains(chats, c => c.ChatMessageId == null);
                Assert.All(chats, c =>
                    Assert.Equal(c.Payload[0] == channel.ChannelHash, c.ChatMessageId != null)
                );
            }
            else
            {
                Assert.True(observers.Length > matched.Length);
            }
        }
    }
}
