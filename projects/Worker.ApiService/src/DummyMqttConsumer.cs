using System.Buffers;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using NodaTime;
using Pulsas.Worker.ApiService.Delivery;

namespace Pulsas.Worker.ApiService;

// Each Worker subscribes independently; acknowledgment follows durable report acceptance.
public class DummyMqttConsumer(
    IOptions<DummyMqttOptions> options,
    ILogger<DummyMqttConsumer> logger,
    IReportReceiver reports
) : BackgroundService, IHealthCheck
{
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    private volatile bool subscribed;
    private long failedAtTicks;

    // Not yet subscribed during startup is not evidence of an interruption.
    internal Instant? SubscriptionFailedSince =>
        Volatile.Read(ref failedAtTicks) switch
        {
            0 => null,
            var ticks => Instant.FromUnixTimeTicks(ticks),
        };
    internal IEnumerable<string> ReceivingRegions => options.Value.ReceivingRegions;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Task OnMessage(MqttApplicationMessageReceivedEventArgs args) =>
            OnMessageReceivedAsync(args, stoppingToken);
        client.ApplicationMessageReceivedAsync += OnMessage;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                        stoppingToken
                    );
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var connection = await client.ConnectAsync(
                        new MqttClientOptionsBuilder()
                            .WithClientId($"pulsas-worker-{Guid.NewGuid():N}"[..23])
                            .WithProtocolVersion(MqttProtocolVersion.V311)
                            .WithCleanSession()
                            .WithWebSocketServer(server => server.WithUri(options.Value.Endpoint))
                            .Build(),
                        timeout.Token
                    );
                    if ((int)connection.ResultCode != 0)
                    {
                        throw new InvalidOperationException(
                            $"MQTT connection refused: {connection.ResultCode}."
                        );
                    }

                    var topics = new MqttClientSubscribeOptionsBuilder();
                    foreach (var region in options.Value.ReceivingRegions)
                    {
                        foreach (var kind in new[] { "status", "packets" })
                        {
                            topics.WithTopicFilter(filter =>
                                filter
                                    .WithTopic($"meshcore/{region}/+/{kind}")
                                    .WithQualityOfServiceLevel(
                                        MqttQualityOfServiceLevel.AtLeastOnce
                                    )
                            );
                        }
                    }
                    var subscription = await client.SubscribeAsync(topics.Build(), timeout.Token);
                    if (
                        subscription.Items.Count != 2 * (1 + options.Value.AdditionalRegions.Length)
                        || subscription.Items.Any(item => (int)item.ResultCode > 2)
                    )
                    {
                        throw new InvalidOperationException(
                            "MQTT broker rejected dummy consumer subscriptions."
                        );
                    }

                    Volatile.Write(ref failedAtTicks, 0);
                    subscribed = true;
                    logger.LogInformation(
                        "Dummy MQTT consumer subscribed to status and packets for {Regions}",
                        string.Join(", ", options.Value.ReceivingRegions)
                    );
                    while (client.IsConnected)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    }
                    RecordFailure();
                    logger.LogWarning("Dummy MQTT consumer disconnected; retrying.");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    RecordFailure();
                    logger.LogWarning(
                        exception,
                        "Dummy MQTT consumer connection/subscription failed; retrying."
                    );
                }
                finally
                {
                    subscribed = false;
                    if (client.IsConnected)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            await client.DisconnectAsync(
                                new MqttClientDisconnectOptions(),
                                cleanup.Token
                            );
                        }
                        catch (Exception exception)
                        {
                            logger.LogWarning(exception, "Dummy MQTT consumer disconnect failed.");
                        }
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            client.ApplicationMessageReceivedAsync -= OnMessage;
        }
    }

    // Keep the first failure time across reconnect attempts.
    private void RecordFailure() =>
        Interlocked.CompareExchange(
            ref failedAtTicks,
            SystemClock.Instance.GetCurrentInstant().ToUnixTimeTicks(),
            0
        );

    private async Task OnMessageReceivedAsync(
        MqttApplicationMessageReceivedEventArgs args,
        CancellationToken cancellationToken
    )
    {
        var arrivedAt = DateTimeOffset.UtcNow;
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Dummy MQTT received {Topic}: {PayloadBytes} bytes, QoS {Qos}, retained {Retained}",
                args.ApplicationMessage.Topic,
                args.ApplicationMessage.Payload.Length,
                args.ApplicationMessage.QualityOfServiceLevel,
                args.ApplicationMessage.Retain
            );
        }
        if (
            args.ApplicationMessage.Topic.EndsWith("/packets", StringComparison.Ordinal)
            || args.ApplicationMessage.Topic.EndsWith("/status", StringComparison.Ordinal)
        )
        {
            try
            {
                await reports.ReceiveReportAsync(
                    new(
                        Guid.NewGuid(),
                        [.. args.ApplicationMessage.Payload.ToArray()],
                        args.ApplicationMessage.Topic,
                        options.Value.Endpoint,
                        arrivedAt
                    ),
                    cancellationToken
                );
            }
            catch (Exception exception)
            {
                args.AutoAcknowledge = false;
                if (!cancellationToken.IsCancellationRequested)
                {
                    // Provider exception messages may contain report data or connection details.
                    logger.LogWarning(
                        "MQTT report enqueue failed; report was not acknowledged ({ErrorType}).",
                        exception.GetType().Name
                    );
                }
                throw;
            }
        }
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult(
            subscribed && client.IsConnected
                ? HealthCheckResult.Healthy(
                    "MQTT subscriptions are active; packet and status reports are durably queued before acknowledgment."
                )
                : HealthCheckResult.Unhealthy("Dummy MQTT consumer is not subscribed.")
        );

    public override void Dispose()
    {
        base.Dispose();
        client.Dispose();
    }
}
