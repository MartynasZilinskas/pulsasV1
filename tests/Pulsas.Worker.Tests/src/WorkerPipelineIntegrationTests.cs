using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Npgsql;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Regions;
using Pulsas.TrafficGenerator;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public class WorkerPipelineIntegrationTests
{
    [PipelineTheory]
    [InlineData("žemaitija-e2e")]
    [InlineData(" ")]
    [MemberData(nameof(RollingCase))]
    public async Task Worker_executable_projects_MQTT_reports_and_archives_duplicates_without_reprocessing(
        string region,
        bool rolling = false
    )
    {
        var oldBinary = Environment.GetEnvironmentVariable("PULSAS_PREVIOUS_WORKER_DLL");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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
            await database.Database.MigrateAsync(
                rolling ? "20261201022849_StorePacketContentResults" : null,
                token
            );
            database.Regions.Add(
                new StoredRegion
                {
                    Id = Guid.NewGuid(),
                    Code = region,
                    CountryCode = "LT",
                }
            );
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
                settings["DummyMqtt__Region"] = region;
                settings["chat__hashtags__0"] = "#qualification";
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
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), token);

            async Task WaitForQueuesAsync(long ingestion, long content)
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
                    if (reader.GetInt64(0) == ingestion && reader.GetInt64(1) == content)
                    {
                        Assert.Equal(0L, reader.GetInt64(2));
                        Assert.Equal(0L, reader.GetInt64(3));
                        Assert.Equal(0L, reader.GetInt64(4));
                        break;
                    }
                    Assert.Equal(0L, reader.GetInt64(4));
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
            var node = await database.MeshNodes.SingleAsync(token);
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
