using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Npgsql;
using Pulsas.Gateway.ApiService;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Regions;
using Pulsas.TrafficGenerator;
using Pulsas.TrafficGenerator.Simulation;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

// Broker tests must not publish to the same regional topics concurrently.
[Collection(nameof(WorkerPipelineIntegrationTests))]
public partial class WorkerPipelineIntegrationTests
{
    [PipelineTheory]
    [InlineData("žemaitija-e2e")]
    [InlineData(" ")]
    [InlineData("Repeater")]
    [InlineData("KaunasV2")]
    [InlineData("Kaunas")]
    [InlineData("Peers")]
    [InlineData("Probes")]
    [InlineData("Sensors")]
    [InlineData("Outages")]
    [InlineData("Regional")]
    [InlineData("Lithuania")]
    [InlineData("Partition")]
    [InlineData("LongLink")]
    [InlineData("Busy")]
    [InlineData("BusyLimit")]
    [InlineData("Custom")]
    [InlineData("Faults")]
    [InlineData("Conversations")]
    [MemberData(nameof(RollingCase))]
    public async Task Worker_executable_projects_MQTT_reports_and_archives_duplicates_without_reprocessing(
        string region,
        bool rolling = false
    )
    {
        var oldBinary = Environment.GetEnvironmentVariable("PULSAS_PREVIOUS_WORKER_DLL");
        // The full channel rotation can use most of the generator's 120-second budget.
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromSeconds(region == "Lithuania" ? 150 : 100)
        );
        var token = deadline.Token;
        var endpoint = Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")!;
        Assert.True(new Uri(endpoint).IsLoopback);
        var admin = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT")!),
            Username = "pgmq_test",
            Database = "postgres",
            Pooling = false,
        };
        var name = "worker_pipeline_" + Guid.NewGuid().ToString("N");
        await using var control = new NpgsqlConnection(admin.ConnectionString);
        await control.OpenAsync(token);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", control))
        {
            await create.ExecuteNonQueryAsync(token);
        }
        var connection = new NpgsqlConnectionStringBuilder(admin.ConnectionString)
        {
            Database = name,
        };
        var root = FindRepositoryRoot();
        var scratch = Path.Combine(root, ".tmp", name);
        Directory.CreateDirectory(scratch);
        using var worker = new Process();
        using var replacement = new Process();
        var startedWorkers = new List<Process>();
        var output = new ConcurrentQueue<string>();
        var replacementOutput = new ConcurrentQueue<string>();
        try
        {
            await using var database = new TrackingDbContext(
                TrackingDatabase
                    .Configure(
                        new DbContextOptionsBuilder<TrackingDbContext>(),
                        connection.ConnectionString
                    )
                    .Options
            );
            string[] regions = region switch
            {
                "Lithuania" => ["VNO", "KUN", "PLQ", "SQQ"],
                "Regional" or "Partition" or "LongLink" => ["KUN", "VNO", "PLQ", "SQQ"],
                "KaunasV2" or "Custom" => ["KUN"],
                _ => [region],
            };
            if (region == "Lithuania")
            {
                await RunSetupAsync();
                var existing = await database.Regions.OrderBy(r => r.Code).ToListAsync(token);
                Assert.Equal(regions.Order(), existing.Select(r => r.Code));
                Assert.All(existing, r => Assert.Equal("LT", r.CountryCode));
                var vilnius = existing.Single(r => r.Code == "VNO");
                vilnius.Name = "Existing Vilnius";
                await database.SaveChangesAsync(token);
                await RunSetupAsync();
                var after = await database
                    .Regions.AsNoTracking()
                    .OrderBy(r => r.Code)
                    .ToListAsync(token);
                Assert.Equal(
                    existing.Select(r => (r.Id, r.Code, r.Name)),
                    after.Select(r => (r.Id, r.Code, r.Name))
                );
            }
            else
            {
                await database.Database.MigrateAsync(
                    rolling ? "20261201022849_StorePacketContentResults" : null,
                    token
                );
                foreach (var code in regions)
                {
                    database.Regions.Add(
                        new StoredRegion
                        {
                            Id = Guid.NewGuid(),
                            Code = code,
                            CountryCode = "LT",
                        }
                    );
                }
            }
            var retiredChannelId = Guid.NewGuid();
            database.Channels.Add(
                new Channel
                {
                    Id = retiredChannelId,
                    Kind = ChannelKind.Hashtag,
                    Name = "#retired",
                    Active = true,
                    Public = true,
                }
            );
            await database.SaveChangesAsync(token);
            StartWorker(
                worker,
                output,
                rolling ? oldBinary! : typeof(ReportQueueProcessor).Assembly.Location,
                "Development"
            );
            await WaitForSubscriptionAsync(worker, output);

            if (!rolling && region is not ("žemaitija-e2e" or " "))
            {
                await using var gateway = GatewayApplication.Build(
                    new WebApplicationOptions
                    {
                        EnvironmentName = "Development",
                        ContentRootPath = scratch,
                    },
                    builder =>
                    {
                        builder.Configuration.Sources.Clear();
                        builder.Configuration.AddInMemoryCollection(
                            new Dictionary<string, string?>
                            {
                                ["Gateway:EnableReceptionReads"] = "true",
                                ["Gateway:CursorSigningKey"] = ReceptionGraphQLTests.TestCursorKey,
                                ["Gateway:WebSocketFrontendOrigin"] = "http://127.0.0.1:5183",
                                ["ConnectionStrings:pulsas"] = connection.ConnectionString,
                            }
                        );
                    }
                );
                gateway.Urls.Add("http://127.0.0.1:0");
                await gateway.StartAsync(token);
                var rounds = region switch
                {
                    "KaunasV2" => 29,
                    "Peers" => 13,
                    "Sensors" => 32,
                    "Repeater" => 2,
                    "Conversations" => 7,
                    _ => 12,
                };
                var browser =
                    Environment.GetEnvironmentVariable("PULSAS_SIMULATOR_BROWSER") == "1"
                    && region is "Kaunas" or "Repeater" or "KaunasV2" or "Lithuania";
                var info = replacement.StartInfo = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = scratch,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                info.Environment.Clear();
                info.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
                info.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
                info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
                info.ArgumentList.Add(typeof(TrafficGeneratorManager).Assembly.Location);
                info.ArgumentList.Add($"--TrafficGenerator:Endpoint={endpoint}");
                if (region != "Lithuania")
                {
                    info.ArgumentList.Add(
                        $"--TrafficGenerator:Scenario={(region == "BusyLimit" ? "Busy" : region)}"
                    );
                }
                if (region == "BusyLimit")
                {
                    info.ArgumentList.Add("--TrafficGenerator:DurationSeconds=2");
                    info.ArgumentList.Add("--TrafficGenerator:MaxReportsPerSecond=4");
                }
                if (region == "Custom")
                {
                    info.ArgumentList.Add(
                        $"--TrafficGenerator:Inventory={Path.Combine(root, "projects/TrafficGenerator/example-network.json")}"
                    );
                }
                info.ArgumentList.Add($"--TrafficGenerator:Region={regions[0]}");
                info.ArgumentList.Add($"--TrafficGenerator:Rounds={rounds}");
                info.ArgumentList.Add("--TrafficGenerator:SimulatedStatus=true");
                var interval =
                    region == "Kaunas" ? 1200
                    : browser && region == "Repeater" ? 16000
                    : 5000;
                info.ArgumentList.Add($"--TrafficGenerator:IntervalMilliseconds={interval}");
                info.ArgumentList.Add(
                    $"--TrafficGenerator:Speed={(browser ? region == "Repeater" ? 1 : 12 : 100)}"
                );
                info.ArgumentList.Add("--TrafficGenerator:StartAt=2026-11-02T10:00:00Z");
                replacement.OutputDataReceived += (_, e) =>
                {
                    if (e.Data != null)
                    {
                        replacementOutput.Enqueue(e.Data);
                    }
                };
                replacement.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null)
                    {
                        replacementOutput.Enqueue(e.Data);
                    }
                };
                Assert.True(replacement.Start());
                startedWorkers.Add(replacement);
                replacement.BeginOutputReadLine();
                replacement.BeginErrorReadLine();
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
                {
                    BaseAddress = await WaitForListenerAsync(),
                };
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
                while (
                    !replacementOutput.Any(l =>
                        l.Contains("Simulated status listener subscribed", StringComparison.Ordinal)
                    )
                )
                {
                    await timer.WaitForNextTickAsync(token);
                }
                async Task<TrafficStatus> Status() =>
                    (await http.GetFromJsonAsync<TrafficStatus>("/traffic/status", token))!;
                var idle = await Status();
                Assert.Equal("Idle", idle.State);
                Assert.Equal(region == "BusyLimit" ? "Busy" : region, idle.Scenario);
                Assert.Equal(0, idle.PublishedPacketReports + idle.PublishedStatusReports);
                Assert.False(await database.MeshPacketReceptions.AnyAsync(token));
                if (browser && region == "Repeater")
                {
                    using var scenario = new NetworkScenario(
                        new() { Scenario = "Repeater", Region = region }
                    );
                    var identity = scenario.Observers[0];
                    using var replay = new MqttClientFactory().CreateMqttClient();
                    await replay.ConnectAsync(
                        new MqttClientOptionsBuilder()
                            .WithProtocolVersion(MqttProtocolVersion.V311)
                            .WithWebSocketServer(s => s.WithUri(endpoint))
                            .Build(),
                        token
                    );
                    var stale = new MqttApplicationMessageBuilder()
                        .WithTopic($"pulsas/simulation/{region}/{identity.PublicKey}/status")
                        .WithPayload(
                            ObserverReports.Status(
                                identity,
                                "online",
                                DateTimeOffset.UtcNow.AddMinutes(-3)
                            )
                        )
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build();
                    await replay.PublishAsync(stale, token);
                    await replay.DisconnectAsync(new MqttClientDisconnectOptions(), token);
                    while (
                        (
                            await http.GetFromJsonAsync<SimulatedObserverStatus[]>(
                                "/traffic/observers",
                                token
                            )
                        )!.Length == 0
                    )
                    {
                        await timer.WaitForNextTickAsync(token);
                    }
                    Assert.False(await database.Observers.AnyAsync(token));
                    Assert.False(await database.Brokers.AnyAsync(token));
                }
                var elapsed = Stopwatch.StartNew();
                if (browser)
                {
                    await CheckBrowserAsync(
                        root,
                        scratch,
                        gateway.Urls.Single(),
                        http.BaseAddress,
                        region,
                        token
                    );
                }
                else
                {
                    using var start = await http.PostAsync("/traffic/start", null, token);
                    start.EnsureSuccessStatusCode();
                }
                TrafficStatus final;
                while ((final = await Status()).State == "Running")
                {
                    await timer.WaitForNextTickAsync(token);
                }
                Assert.True(
                    final.State == (region == "BusyLimit" ? "DurationLimit" : "Completed"),
                    string.Join('\n', replacementOutput.TakeLast(25))
                );
                if (region == "BusyLimit")
                {
                    Assert.InRange(final.PublishedPacketReports, 1, 8);
                    Assert.True(final.CompletedRounds < rounds);
                }
                else
                {
                    Assert.Equal(rounds, final.CompletedRounds);
                }
                if (browser && region == "Repeater")
                {
                    Assert.Equal(6, final.PublishedStatusReports);
                }
                var count = final.PublishedPacketReports;
                Assert.Equal(0, final.Failures);
                if (region == "Kaunas")
                {
                    // Five reports per advert and two per chat in the original fixture.
                    Assert.Equal(rounds + (count - rounds * 5) / 2, final.OriginEvents);
                }
                if (region is "Busy" or "Faults" or "Lithuania")
                {
                    Assert.True(elapsed.Elapsed.TotalSeconds >= (count - 1) / 25d);
                }
                Assert.True(count > 0);
                Console.WriteLine(
                    $"{region}: events={final.OriginEvents}, status={final.PublishedStatusReports}, failures={final.Failures}"
                );
                await WaitForQueuesAsync(count, null, region == "Faults" ? 4 : 0);
                if (region == "Faults")
                {
                    Assert.Equal(
                        2,
                        output.Count(l =>
                            l.Contains("InvalidSignature", StringComparison.Ordinal)
                            && l.Contains("quarantined", StringComparison.Ordinal)
                        )
                    );
                    Assert.Equal(
                        2,
                        output.Count(l =>
                            l.Contains("MalformedJson", StringComparison.Ordinal)
                            && l.Contains("quarantined", StringComparison.Ordinal)
                        )
                    );
                    Assert.Equal(
                        2,
                        output.Count(l =>
                            l.Contains("Duplicate reception", StringComparison.Ordinal)
                        )
                    );
                }
                await CheckScenarioAsync(region, database, gateway.Urls.Single(), count, token);
                var snapshot = await http.GetFromJsonAsync<SimulatedObserverStatus[]>(
                    "/traffic/observers",
                    token
                );
                Assert.NotEmpty(snapshot!);
                Assert.All(snapshot!, item => Assert.Equal("offline", item.State));
                if (regions.Length > 1)
                {
                    Assert.Equal(region == "Lithuania" ? 25 : 5, snapshot!.Length);
                }
                if (region == "Conversations")
                {
                    var contents = await database.PacketContents.AsNoTracking().ToListAsync(token);
                    Assert.Contains(contents, c =>
                        c.Type == PacketType.GroupText && c.ChatMessageId != null
                    );
                    Assert.Equal(6, await database.ChatMessages.CountAsync(token));
                    Assert.Contains(await database.MeshNodes.ToListAsync(token), n =>
                        n.Name == "Renamed"
                    );
                    Assert.True(
                        await database.MeshPacketReceptions.CountAsync(token) > contents.Count
                    );
                }
                if (region is "KaunasV2" or "Outages" or "Busy")
                {
                    var keys = await database
                        .Observers.OrderBy(o => o.Id)
                        .Select(o => o.PublicKey)
                        .ToArrayAsync(token);
                    using var again = await http.PostAsync("/traffic/start", null, token);
                    var restart = await again.Content.ReadFromJsonAsync<TrafficStatus>(token);
                    Assert.NotEqual(final.RunId, restart!.RunId);
                    while ((await Status()).PublishedPacketReports == 0)
                    {
                        await timer.WaitForNextTickAsync(token);
                    }
                    using var stop = await http.PostAsync("/traffic/stop", null, token);
                    var stopped = await stop.Content.ReadFromJsonAsync<TrafficStatus>(token);
                    Assert.Equal("Stopped", stopped!.State);
                    await WaitForQueuesAsync(count + stopped.PublishedPacketReports, null);
                    Assert.Equal(
                        keys,
                        await database
                            .Observers.OrderBy(o => o.Id)
                            .Select(o => o.PublicKey)
                            .ToArrayAsync(token)
                    );
                    Assert.Equal(count, await database.MeshPacketReceptions.LongCountAsync(token));
                    Assert.False(
                        await database.Observers.AnyAsync(o => o.LastOnlineAt != null, token)
                    );
                    Assert.False(
                        await database.Brokers.AnyAsync(o => o.LastOnlineAt != null, token)
                    );
                }
                if (region != "Repeater")
                {
                    return;
                }
                var savedHops = await database
                    .ResolvedHops.OrderBy(h => h.ReceptionId)
                    .ThenBy(h => h.Position)
                    .Select(h => new
                    {
                        h.ReceptionId,
                        h.Position,
                        h.NodeId,
                    })
                    .ToArrayAsync(token);
                await database.ResolvedHops.ExecuteDeleteAsync(token);
                // Setup no longer fills the index automatically; only the explicit
                // administrative repair does.
                await RunSetupAsync();
                Assert.Empty(await database.ResolvedHops.ToArrayAsync(token));
                await RunSetupAsync(rebuild: true);
                Assert.Equal(
                    savedHops,
                    await database
                        .ResolvedHops.OrderBy(h => h.ReceptionId)
                        .ThenBy(h => h.Position)
                        .Select(h => new
                        {
                            h.ReceptionId,
                            h.Position,
                            h.NodeId,
                        })
                        .ToArrayAsync(token)
                );
                var relay = await database.MeshNodes.SingleAsync(n => n.Name == "Relay", token);
                var source = await database.MeshNodes.SingleAsync(n => n.Name == "Sender", token);
                var pair = await database
                    .MeshPacketReceptions.AsNoTracking()
                    .Include(r => r.Observer)
                    .Include(r => r.Packet)
                    .Where(r =>
                        r.Packet!.Content.VerifiedAdvertKey
                        == Convert.ToHexStringLower(source.PublicKey)
                    )
                    .ToListAsync(token);
                Assert.Equal(2, pair.Count);
                Assert.Equal(2, pair.Select(r => r.PacketId).Distinct().Count());
                Assert.Single(pair.Select(r => r.Packet!.ContentId).Distinct());
                foreach (var row in pair)
                {
                    Assert.True(PacketCodec.TryDecode(row.RawPacket!, out var frame));
                    var direct = row.Observer.PublicKey.SequenceEqual(relay.PublicKey);
                    Assert.Equal(
                        direct ? Array.Empty<byte>() : relay.PublicKey[..2],
                        frame.Path.ToArray()
                    );
                    Assert.Equal((short)2, row.Packet!.PathPrefixWidth);
                    Assert.Equal(
                        direct
                            ? Array.Empty<string>()
                            : new[] { Convert.ToHexStringLower(relay.PublicKey[..2]) },
                        row.Packet.PathPrefixes ?? []
                    );
                }
                Assert.Equal(2, pair.Select(r => r.ObserverId).Distinct().Count());
                var factory = new ScenarioDatabase(connection.ConnectionString);
                var activity = Assert.Single(
                    await new NodeActivityManager(factory, new()).ReadActivityAsync(
                        [relay.Id],
                        token
                    )
                );
                var listener = pair.Single(row =>
                    !row.Observer.PublicKey.SequenceEqual(relay.PublicKey)
                ).Observer.PublicKey;
                var listenerId = await database
                    .MeshNodes.Where(n => n.PublicKey == listener)
                    .Select(n => n.Id)
                    .SingleAsync(token);
                Assert.Collection(
                    activity.Neighbors,
                    incoming =>
                        Assert.Equal(
                            (source.Id, 2, 0),
                            (incoming.Id, incoming.Incoming, incoming.Outgoing)
                        ),
                    outgoing =>
                        Assert.Equal(
                            (listenerId, 0, 1),
                            (outgoing.Id, outgoing.Incoming, outgoing.Outgoing)
                        )
                );
                var relayObserverId = pair.Single(r =>
                    r.Observer.PublicKey.SequenceEqual(relay.PublicKey)
                ).ObserverId;
                Assert.True(
                    await database.NeighbourObservations.AnyAsync(
                        n =>
                            n.AdvertiserNodeId == source.Id
                            && n.FirstHopPrefix == null
                            && n.ObserverId == relayObserverId,
                        token
                    )
                );
                return;
            }

            async Task RunSetupAsync(bool rebuild = false)
            {
                var info = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = scratch,
                    UseShellExecute = false,
                };
                info.ArgumentList.Add(
                    Path.Combine(AppContext.BaseDirectory, "Pulsas.DatabaseSetup.dll")
                );
                if (rebuild)
                {
                    info.ArgumentList.Add("--RebuildResolvedHops=true");
                }
                info.Environment.Clear();
                info.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
                info.Environment["DOTNET_ENVIRONMENT"] = "Development";
                info.Environment["ConnectionStrings__pulsas"] = connection.ConnectionString;
                for (var i = 0; i < regions.Length; i++)
                {
                    info.Environment[$"AspireFixture__LithuaniaRegions__{i}"] = regions[i];
                }
                using var process = Process.Start(info)!;
                try
                {
                    await process.WaitForExitAsync(token);
                    Assert.Equal(0, process.ExitCode);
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

            void StartWorker(
                Process process,
                ConcurrentQueue<string> lines,
                string binary,
                string environment
            )
            {
                process.StartInfo = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = scratch,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                process.StartInfo.ArgumentList.Add(Path.GetFullPath(binary));
                // Never inherit operator secrets, telemetry exporters, Aspire endpoints or user-secrets settings.
                var settings = process.StartInfo.Environment;
                settings.Clear();
                settings["PATH"] = Environment.GetEnvironmentVariable("PATH");
                settings["ASPNETCORE_ENVIRONMENT"] = environment;
                settings["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
                settings["ConnectionStrings__pulsas"] = connection.ConnectionString;
                settings["DummyMqtt__Endpoint"] = endpoint;
                settings["DummyMqtt__Region"] = regions[0];
                for (var i = 1; i < regions.Length; i++)
                {
                    settings[$"DummyMqtt__AdditionalRegions__{i - 1}"] = regions[i];
                }
                if (region == "Lithuania")
                {
                    settings["AspireFixture__LithuaniaChat"] = "true";
                    settings["GeographyCatalogue"] = Path.Combine(
                        root,
                        "geography",
                        "catalogue.json"
                    );
                }
                else
                {
                    settings["chat__hashtags__0"] = region
                        is "Conversations"
                            or "KaunasV2"
                            or "Kaunas"
                        ? "#test"
                        : "#qualification";
                }
                settings["ReportDelivery__PollDelayMilliseconds"] = "25";
                settings["ReportDelivery__ContentConcurrency"] = "4";
                settings["ReportDelivery__Enabled"] = "true";
                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data is not null)
                    {
                        lines.Enqueue(e.Data);
                    }
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is not null)
                    {
                        lines.Enqueue(e.Data);
                    }
                };
                Assert.True(process.Start());
                startedWorkers.Add(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }

            async Task WaitForSubscriptionAsync(Process process, ConcurrentQueue<string> lines)
            {
                using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
                while (
                    !lines.Any(line =>
                        line.Contains("Dummy MQTT consumer subscribed", StringComparison.Ordinal)
                    )
                )
                {
                    Assert.False(process.HasExited, string.Join(Environment.NewLine, lines));
                    await poll.WaitForNextTickAsync(token);
                }
            }

            var retiredChannel = await database
                .Channels.AsNoTracking()
                .SingleAsync(channel => channel.Id == retiredChannelId, token);
            Assert.False(retiredChannel.Active);
            Assert.False(retiredChannel.Public);

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithWebSocketServer(server => server.WithUri(endpoint))
                    .Build(),
                token
            );
            using var sender = AdvertSigningKey.Generate();
            using var observerKey = AdvertSigningKey.Generate();
            var observer = Convert.ToHexStringLower(observerKey.PublicKey.AsSpan());
            var at = DateTimeOffset.UtcNow;
            var raw = ObserverReports.CreateAdvert(sender, 1, at);
            var advert = PacketCodec
                .Decode(Convert.FromHexString(raw))
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: packet => packet
                );
            var advertGroup =
                $"4:0:{Convert.ToHexStringLower(SHA256.HashData(advert.Payload.AsSpan()))}";
            async Task Publish(
                string packet,
                DateTimeOffset timestamp,
                object? origin,
                bool includeOrigin
            )
            {
                var report = new Dictionary<string, object?>
                {
                    ["type"] = "PACKET",
                    ["direction"] = "rx",
                    ["timestamp"] = timestamp,
                    ["raw"] = packet,
                    ["RSSI"] = -75,
                    ["SNR"] = 8.5,
                };
                if (includeOrigin)
                {
                    report["origin_id"] = origin;
                }
                await publisher.PublishAsync(
                    new MqttApplicationMessageBuilder()
                        .WithTopic($"meshcore/{region}/{observer}/packets")
                        .WithPayload(JsonSerializer.SerializeToUtf8Bytes(report))
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build(),
                    token
                );
            }
            await Publish(raw, at, null, false);
            if (rolling)
            {
                await WaitForQueuesAsync(1, 1);
                await database.Database.MigrateAsync(token);
                StartWorker(
                    replacement,
                    replacementOutput,
                    typeof(ReportQueueProcessor).Assembly.Location,
                    "Production"
                );
                await WaitForSubscriptionAsync(replacement, replacementOutput);
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
                var address = await WaitForListenerAsync();
                await AssertProbeAsync("/ready", HttpStatusCode.OK);
                await using var missingArchive = new NpgsqlConnection(connection.ConnectionString);
                await missingArchive.OpenAsync(token);
                await using var hide = new NpgsqlCommand(
                    "ALTER TABLE pgmq.a_packet_content RENAME TO hidden_archive",
                    missingArchive
                );
                await hide.ExecuteNonQueryAsync(token);
                await AssertProbeAsync("/ready", HttpStatusCode.ServiceUnavailable);
                await AssertProbeAsync("/alive", HttpStatusCode.OK);
                await using var restore = new NpgsqlCommand(
                    "ALTER TABLE pgmq.hidden_archive RENAME TO a_packet_content",
                    missingArchive
                );
                await restore.ExecuteNonQueryAsync(token);
                await AssertProbeAsync("/ready", HttpStatusCode.OK);

                async Task AssertProbeAsync(string path, HttpStatusCode expected)
                {
                    using var response = await http.GetAsync(new Uri(address, path), token);
                    Assert.Equal(expected, response.StatusCode);
                }
            }
            await Publish(raw, at, 42, true);
            await Publish(raw, at, new string('b', 64), true);
            await Publish(raw, at.AddTicks(1), null, false);
            using var channelKey = GroupChannelKey.FromHashtag("#qualification");
            const string text = "[unverified] isolated MQTT qualification";
            foreach (byte attempt in new byte[] { 0, 1 })
            {
                var payload = GroupTextCodec
                    .Encode(new(checked((uint)at.ToUnixTimeSeconds()), text, attempt), channelKey)
                    .Match(
                        left: error => throw new InvalidOperationException(error.ToString()),
                        right: bytes => bytes
                    );
                var packet = Convert.ToHexStringLower(
                    PacketCodec.Encode(
                        PacketCodec.Create(RouteType.Flood, PacketType.GroupText, payload)
                    )
                );
                await Publish(packet, at, null, false);
            }
            await WaitForQueuesAsync(rolling ? 11 : 6, 4);
            if (rolling)
            {
                await StopAsync(worker, token);
                await Publish(raw, at.AddTicks(2), null, false);
                await WaitForQueuesAsync(12, 5);
            }
            else
            {
                foreach (var state in new[] { "online", "offline" })
                {
                    await publisher.PublishAsync(
                        new MqttApplicationMessageBuilder()
                            .WithTopic($"meshcore/{region}/{observer}/status")
                            .WithPayload(
                                ObserverReports.Status(
                                    new(observer, "Status test"),
                                    state,
                                    DateTimeOffset.UtcNow
                                )
                            )
                            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                            .Build(),
                        token
                    );
                    var online = state == "online";
                    await WaitForQueuesAsync(online ? 7 : 8, 4);
                    var presence = await database.Observers.AsNoTracking().SingleAsync(token);
                    Assert.Equal("Status test", presence.Name);
                    Assert.Equal("RAK4631", presence.HardwareModel);
                    Assert.Equal("v1.17.0", presence.FirmwareVersion);
                    Assert.Equal("meshcore-dev/meshcore-ha:3.0.7", presence.ClientVersion);
                    Assert.True(presence.DeviceUptimeSeconds > 0);
                    Assert.Equal(region, presence.StatusRegionCode);
                    Assert.NotNull(presence.LastOnlineAt);
                    Assert.Equal(online, presence.OnlineSince != null);
                    Assert.Equal(online, presence.LastStatusAt == presence.LastOnlineAt);
                }
            }
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), token);

            async Task WaitForQueuesAsync(long ingestion, long? content, long quarantine = 0)
            {
                await using var connectionCheck = new NpgsqlConnection(connection.ConnectionString);
                await connectionCheck.OpenAsync(token);
                await using var counts = connectionCheck.CreateCommand();
                counts.CommandText =
                    "SELECT (SELECT count(*) FROM pgmq.a_ingestion), (SELECT count(*) FROM pgmq.a_packet_content), (SELECT count(*) FROM pgmq.q_ingestion), (SELECT count(*) FROM pgmq.q_packet_content), (SELECT count(*) FROM pgmq.q_ingestion_quarantine)";
                using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
                while (true)
                {
                    var active =
                        rolling && startedWorkers.Contains(replacement) ? replacement : worker;
                    Assert.False(
                        active.HasExited,
                        string.Join(Environment.NewLine, output.Concat(replacementOutput))
                    );
                    await using var reader = await counts.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    if (
                        reader.GetInt64(0) == ingestion
                        && (
                            content == null
                                ? reader.GetInt64(2) == 0 && reader.GetInt64(3) == 0
                                : reader.GetInt64(1) == content
                        )
                    )
                    {
                        Assert.Equal(0L, reader.GetInt64(2));
                        Assert.Equal(0L, reader.GetInt64(3));
                        Assert.Equal(quarantine, reader.GetInt64(4));
                        break;
                    }
                    Assert.InRange(reader.GetInt64(4), 0L, quarantine);
                    await poll.WaitForNextTickAsync(token);
                }
            }

            async Task<Uri> WaitForListenerAsync()
            {
                const string listening = "Now listening on: ";
                using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
                while (true)
                {
                    Assert.False(
                        replacement.HasExited,
                        string.Join(Environment.NewLine, replacementOutput)
                    );
                    var line = replacementOutput.FirstOrDefault(value =>
                        value.Contains(listening, StringComparison.Ordinal)
                    );
                    if (line is not null)
                    {
                        var address = line[
                            (line.IndexOf(listening, StringComparison.Ordinal) + listening.Length)..
                        ];
                        var uri = new Uri(address);
                        Assert.True(uri.IsLoopback);
                        return uri;
                    }
                    await poll.WaitForNextTickAsync(token);
                }
            }
            await database.Database.OpenConnectionAsync(token);
            await using var grouped = database.Database.GetDbConnection().CreateCommand();
            grouped.CommandText =
                "SELECT count(*) FROM pgmq.a_packet_content WHERE headers->>'x-pgmq-group' = @group";
            var groupParameter = grouped.CreateParameter();
            groupParameter.ParameterName = "group";
            groupParameter.Value = advertGroup;
            grouped.Parameters.Add(groupParameter);
            Assert.Equal(rolling ? 3L : 2L, await grouped.ExecuteScalarAsync(token));

            var receptions = await database
                .MeshPacketReceptions.AsNoTracking()
                .Include(row => row.Observer)
                .Include(row => row.Packet)
                    .ThenInclude(packet => packet!.Content)
                .ToListAsync(token);
            Assert.Equal(rolling ? 5 : 4, receptions.Count);
            Assert.All(receptions, row =>
            {
                Assert.Equal(observer, Convert.ToHexStringLower(row.Observer.PublicKey));
                Assert.Equal(region, row.RegionCode);
                Assert.NotNull(row.ReceptionIdentity);
                Assert.Null(row.HeardAt);
            });
            var node = await database.MeshNodes.SingleAsync(
                n => n.AdvertMetadataTimestamp != null,
                token
            );
            Assert.Equal(sender.PublicKey.ToArray(), node.PublicKey);
            Assert.Equal("synthetic-1", node.Name);
            var messages = await database.ChatMessages.ToArrayAsync(token);
            Assert.Equal(2, messages.Length);
            Assert.All(messages, message =>
            {
                Assert.Equal(text, message.Text);
                Assert.Null(message.ClaimedSenderName);
                Assert.Single(receptions, row => row.Packet!.Content.ChatMessageId == message.Id);
            });
            Assert.Equal(
                rolling ? 7 : 2,
                output
                    .Concat(replacementOutput)
                    .Count(line => line.Contains("Duplicate reception", StringComparison.Ordinal))
            );
            Assert.DoesNotContain(output, line =>
                line.Contains(text, StringComparison.Ordinal)
                || line.Contains(raw, StringComparison.Ordinal)
            );
        }
        finally
        {
            foreach (var process in startedWorkers)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", control);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
            Directory.Delete(scratch, recursive: true);
        }
    }

    public static IEnumerable<object[]> RollingCase =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PULSAS_PREVIOUS_WORKER_DLL"))
            ? []
            :
            [
                ["rolling-e2e", true],
            ];

    private class ScenarioDatabase(string connection) : IDbContextFactory<TrackingDbContext>
    {
        public TrackingDbContext CreateDbContext() =>
            new(
                TrackingDatabase
                    .Configure(new DbContextOptionsBuilder<TrackingDbContext>(), connection)
                    .Options
            );
    }

    private static async Task StopAsync(Process worker, CancellationToken cancellationToken)
    {
        using var signal = Process.Start("kill", $"-TERM {worker.Id}")!;
        await signal.WaitForExitAsync(cancellationToken);
        Assert.Equal(0, signal.ExitCode);
        await worker.WaitForExitAsync(cancellationToken);
        Assert.Equal(0, worker.ExitCode);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Pulsas.slnx")))
        {
            directory = directory.Parent
                ?? throw new InvalidOperationException("Run from the repository checkout.");
        }
        return directory.FullName;
    }

    private class PipelineTheoryAttribute : TheoryAttribute
    {
        public PipelineTheoryAttribute()
        {
            if (
                Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT") is null
                || string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")
                )
            )
            {
                Skip =
                    "Set both isolated PGMQ port and loopback MQTT endpoint to qualify the real Worker executable.";
            }
        }
    }
}
