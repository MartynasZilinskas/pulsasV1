using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Funcky;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Pulsas.MeshCore.Cryptography;
using Pulsas.TrafficGenerator;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.Worker.ApiService.Delivery.IReportReceiver;

namespace Pulsas.Worker.Tests;

[Collection(nameof(WorkerPipelineIntegrationTests))]
public class DummyMqttTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("canceled")]
    public async Task Callback_awaits_durable_acceptance_and_only_acknowledges_on_success(
        string outcome
    )
    {
        var acceptance = new TaskCompletionSource<Unit>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var receiver = new PendingAcceptance(acceptance.Task);
        using var consumer = new DummyMqttConsumer(
            Options.Create(new DummyMqttOptions()),
            new CaptureLogger<DummyMqttConsumer>(),
            receiver
        );
        var message = new MqttApplicationMessageBuilder()
            .WithTopic("meshcore/VNO/test/packets")
            .WithPayload([1, 2, 3])
            .Build();
        var args = new MqttApplicationMessageReceivedEventArgs(
            "test",
            message,
            new MqttPublishPacket(),
            (_, _) => Task.CompletedTask
        );
        // Invoke the real callback without starting a broker or changing its public API.
        var callback = typeof(DummyMqttConsumer).GetMethod(
            "OnMessageReceivedAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        var handling = (Task)callback.Invoke(consumer, [args, CancellationToken.None])!;
        Assert.False(handling.IsCompleted);
        if (outcome == "success")
        {
            acceptance.SetResult(Unit.Value);
            await handling;
            Assert.True(args.AutoAcknowledge);
        }
        else if (outcome == "failure")
        {
            var failure = new InvalidOperationException("acceptance failed");
            acceptance.SetException(failure);
            Assert.Same(
                failure,
                await Assert.ThrowsAsync<InvalidOperationException>(() => handling)
            );
            Assert.False(args.AutoAcknowledge);
        }
        else if (outcome == "canceled")
        {
            acceptance.SetCanceled();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handling);
            Assert.False(args.AutoAcknowledge);
        }
    }

    private class PendingAcceptance(Task<Unit> completion) : IReportReceiver
    {
        public Task<Unit> ReceiveReportAsync(
            ReceiveReportInput input,
            CancellationToken cancellationToken
        ) => completion;
    }

    [Theory]
    [InlineData("mqtt://localhost:1883", "VNO", false)]
    [InlineData("ws://user:password@localhost/mqtt", "VNO", false)]
    [InlineData("ws://localhost:9001/mqtt#fragment", "VNO", false)]
    [InlineData("ws://localhost:9001/mqtt", "V/+", false)]
    [InlineData("ws://localhost:9001/mqtt", "vno", true)]
    [InlineData("ws://localhost:9001/mqtt", "east-lithuania", true)]
    [InlineData("ws://localhost:9001/mqtt", "a#b", false)]
    [InlineData("ws://localhost:9001/mqtt", " east", true)]
    [InlineData("ws://localhost:9001/mqtt", " ", true)]
    [InlineData("ws://localhost:9001/mqtt", "", false)]
    [InlineData("ws://localhost:9001/mqtt", "a\0b", false)]
    [InlineData("ws://localhost:9001/mqtt", "VNO", true)]
    [InlineData("wss://broker.example/mqtt", "KUN", true)]
    public void Validates_configuration(string endpoint, string region, bool expected) =>
        Assert.Equal(
            expected,
            new DummyMqttOptions { Endpoint = endpoint, Region = region }.IsValid()
        );

    [Fact]
    public void Additional_regions_require_distinct_literal_topic_segments()
    {
        var options = new DummyMqttOptions
        {
            Region = "KUN",
            AdditionalRegions = ["PLQ", "VNO", "SQQ"],
        };
        Assert.True(options.IsValid());
        Assert.False((options with { AdditionalRegions = ["KUN"] }).IsValid());
        Assert.False((options with { AdditionalRegions = ["+"] }).IsValid());
    }

    [Theory]
    [InlineData("VNO", true)]
    [InlineData("east-lithuania", true)]
    [InlineData("vno", true)]
    [InlineData(" ", true)]
    [InlineData("", false)]
    [InlineData("east/south", false)]
    [InlineData("east+", false)]
    [InlineData("east#", false)]
    public void Generator_uses_generic_topic_safe_regions(string region, bool expected) =>
        Assert.Equal(expected, new TrafficGeneratorOptions { Region = region }.IsValid());

    [WorkerBrokerFact]
    public async Task Local_generator_sends_online_heartbeats_and_disconnects_to_the_worker()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var endpoint = Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")!;
        Assert.True(new Uri(endpoint).IsLoopback);
        var options = new TrafficGeneratorOptions { Endpoint = endpoint, Rounds = 5 };
        Assert.True(options.IsValid());
        var received = new CaptureReports();
        using var consumer = new DummyMqttConsumer(
            Options.Create(
                new DummyMqttOptions
                {
                    Endpoint = endpoint,
                    AdditionalRegions = ["KUN", "PLQ", "SQQ"],
                }
            ),
            NullLogger<DummyMqttConsumer>.Instance,
            received
        );
        using var generator = new TrafficGeneratorManager(
            Options.Create(options),
            NullLogger<TrafficGeneratorManager>.Instance
        );
        await consumer.StartAsync(token);
        try
        {
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while ((await consumer.CheckHealthAsync(new(), token)).Status != HealthStatus.Healthy)
            {
                await poll.WaitForNextTickAsync(token);
            }
            await generator.StartAsync(token);
            const int observers = 25;
            while (
                generator.Status.PublishedStatusReports < 2 * observers
                && generator.Status.State == "Running"
            )
            {
                await poll.WaitForNextTickAsync(token);
            }
            var stopped = await generator.StopAsync(token);
            Assert.Equal("Stopped", stopped.State);
            Assert.Equal(3 * observers, stopped.PublishedStatusReports);
            while (
                received.Inputs.Count(input =>
                    input.Topic.EndsWith("/status", StringComparison.Ordinal)
                ) < stopped.PublishedStatusReports
            )
            {
                await poll.WaitForNextTickAsync(token);
            }
            var statuses = received
                .Inputs.Where(input => input.Topic.EndsWith("/status", StringComparison.Ordinal))
                .GroupBy(input => input.Topic)
                .ToArray();
            Assert.Equal(observers, statuses.Length);
            foreach (var reports in statuses)
            {
                var states = reports.Select(report =>
                {
                    using var json = JsonDocument.Parse(report.OriginalReport.AsMemory());
                    Assert.Equal(
                        reports.Key.Split('/')[2],
                        json.RootElement.GetProperty("origin_id").GetString()
                    );
                    return json.RootElement.GetProperty("status").GetString();
                });
                Assert.Equal(["online", "online", "offline"], states);
            }
        }
        finally
        {
            await generator.StopAsync(CancellationToken.None);
            await consumer.StopAsync(CancellationToken.None);
        }
    }

    [WorkerBrokerFact]
    public async Task Subscribes_receives_both_topics_and_disconnects_on_shutdown()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var endpoint = Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")!;
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri));
        Assert.True(uri.IsLoopback, "This opt-in test is restricted to a local broker.");
        var logger = new CaptureLogger<DummyMqttConsumer>();
        var received = new CaptureReports();
        using var consumer = new DummyMqttConsumer(
            Options.Create(new DummyMqttOptions { Endpoint = endpoint, Region = "TST" }),
            logger,
            received
        );
        var context = new HealthCheckContext();
        Assert.Equal(
            HealthStatus.Unhealthy,
            (await consumer.CheckHealthAsync(context, token)).Status
        );
        await consumer.StartAsync(token);
        try
        {
            while ((await consumer.CheckHealthAsync(context, token)).Status != HealthStatus.Healthy)
            {
                await Task.Delay(25, token);
            }

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithWebSocketServer(server => server.WithUri(endpoint))
                    .Build(),
                token
            );
            var observer = Guid.NewGuid().ToString("N");
            foreach (var kind in new[] { "status", "packets" })
            {
                var topic = $"meshcore/TST/{observer}/{kind}";
                await publisher.PublishAsync(
                    new MqttApplicationMessageBuilder()
                        .WithTopic(topic)
                        .WithPayload("synthetic")
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build(),
                    token
                );
                while (
                    !logger.Messages.Any(message =>
                        message.Contains($"Dummy MQTT received {topic}: 9 bytes")
                    )
                )
                {
                    await Task.Delay(25, token);
                }
            }
            using var sender = AdvertSigningKey.Generate();
            var at = DateTimeOffset.UtcNow;
            var identity = new ObserverIdentity(new string('a', 64), "synthetic-observer");
            await publisher.PublishAsync(
                new MqttApplicationMessageBuilder()
                    .WithTopic($"meshcore/TST/{identity.PublicKey}/packets")
                    .WithPayload(
                        ObserverReports.Packet(
                            identity,
                            ObserverReports.CreateAdvert(sender, 1, at),
                            at
                        )
                    )
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build(),
                token
            );
            while (!received.Inputs.Any(input => input.Topic.Contains(identity.PublicKey)))
            {
                await Task.Delay(25, token);
            }
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), token);
        }
        finally
        {
            await consumer.StopAsync(token);
        }
        Assert.Equal(
            HealthStatus.Unhealthy,
            (await consumer.CheckHealthAsync(context, token)).Status
        );
    }

    // A reserved, bound but non-listening loopback port refuses the first two attempts.
    // Warnings carrying an exception mark each real failed attempt; the endpoint then
    // switches to the approved broker, which subscribes and delivers for real.
    [WorkerBrokerFact]
    public async Task Failed_reconnects_keep_the_first_failure_until_subscription_succeeds()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var broker = Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")!;
        Assert.True(new Uri(broker).IsLoopback, "This opt-in test targets a local broker only.");
        using var reserved = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Stream,
            ProtocolType.Tcp
        );
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var refused = $"ws://127.0.0.1:{((IPEndPoint)reserved.LocalEndPoint!).Port}/mqtt";
        var regions = new DummyMqttOptions
        {
            Endpoint = refused,
            Region = "retry-main",
            AdditionalRegions = ["retry-east", "retry-west"],
        };
        var options = new SwitchableOptions(regions);
        var warnings = Channel.CreateUnbounded<Exception>();
        var logger = new CaptureLogger<DummyMqttConsumer>(warnings.Writer);
        var received = new CaptureReports();
        using var consumer = new DummyMqttConsumer(options, logger, received);
        // These internal values are what HourlyCompaction hands to the observer report check.
        Assert.Equal(["retry-main", "retry-east", "retry-west"], consumer.ReceivingRegions);
        Assert.Null(consumer.SubscriptionFailedSince);
        await consumer.StartAsync(token);
        try
        {
            await warnings.Reader.ReadAsync(token);
            var firstFailure = consumer.SubscriptionFailedSince;
            Assert.NotNull(firstFailure);

            // The consumer waits five seconds before retrying; that failed attempt must
            // keep the first failure time rather than replace it.
            await warnings.Reader.ReadAsync(token);
            Assert.Equal(firstFailure, consumer.SubscriptionFailedSince);

            options.Switch(regions with { Endpoint = broker });
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while ((await consumer.CheckHealthAsync(new(), token)).Status != HealthStatus.Healthy)
            {
                await poll.WaitForNextTickAsync(token);
            }
            Assert.Null(consumer.SubscriptionFailedSince);
            Assert.Equal(["retry-main", "retry-east", "retry-west"], consumer.ReceivingRegions);

            using var publisher = new MqttClientFactory().CreateMqttClient();
            await publisher.ConnectAsync(
                new MqttClientOptionsBuilder()
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithWebSocketServer(server => server.WithUri(broker))
                    .Build(),
                token
            );
            var observer = Guid.NewGuid().ToString("N");
            string[] expected =
            [
                $"meshcore/retry-main/{observer}/status",
                $"meshcore/retry-east/{observer}/packets",
                $"meshcore/retry-west/{observer}/status",
            ];
            foreach (var topic in expected)
            {
                await publisher.PublishAsync(
                    new MqttApplicationMessageBuilder()
                        .WithTopic(topic)
                        .WithPayload("synthetic")
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                        .Build(),
                    token
                );
                while (!received.Inputs.Any(input => input.Topic == topic))
                {
                    await poll.WaitForNextTickAsync(token);
                }
            }
            await publisher.DisconnectAsync(new MqttClientDisconnectOptions(), token);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await consumer.StopAsync(cleanup.Token);
        }
        Assert.Equal(
            HealthStatus.Unhealthy,
            (await consumer.CheckHealthAsync(new(), CancellationToken.None)).Status
        );
    }

    private class SwitchableOptions(DummyMqttOptions initial) : IOptions<DummyMqttOptions>
    {
        private DummyMqttOptions current = initial;

        public DummyMqttOptions Value => Volatile.Read(ref current);

        public void Switch(DummyMqttOptions next) => Volatile.Write(ref current, next);
    }

    private class CaptureReports : IReportReceiver
    {
        public ConcurrentQueue<ReceiveReportInput> Inputs { get; } = new();

        public Task<Unit> ReceiveReportAsync(
            ReceiveReportInput input,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inputs.Enqueue(input);
            return Task.FromResult(Unit.Value);
        }
    }

    private class WorkerBrokerFactAttribute : FactAttribute
    {
        public WorkerBrokerFactAttribute()
        {
            if (
                string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable("PULSAS_WORKER_MQTT_ENDPOINT")
                )
            )
            {
                Skip = "Set PULSAS_WORKER_MQTT_ENDPOINT to an isolated local WebSocket broker.";
            }
        }
    }

    internal class CaptureLogger<T>(ChannelWriter<Exception>? warnings = null) : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Messages.Enqueue(formatter(state, exception));
            if (logLevel == LogLevel.Warning && exception is not null)
            {
                warnings?.TryWrite(exception);
            }
        }
    }
}
