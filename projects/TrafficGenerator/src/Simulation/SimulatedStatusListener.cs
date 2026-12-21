using System.Buffers;
using System.Net;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Pulsas.TrafficGenerator.Simulation;

// Development-only listener for synthetic observer status. It subscribes to its own
// simulation namespace and never touches the Worker's live presence topics.
public class SimulatedStatusListener(
    IOptions<TrafficGeneratorOptions> options,
    SimulatedStatusSnapshot snapshot,
    ILogger<SimulatedStatusListener> logger
) : BackgroundService
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var endpoint = new Uri(options.Value.Endpoint);
        if (!IsLoopbackBroker(endpoint))
        {
            logger.LogWarning(
                "Simulated status listener requires a loopback broker; {Scheme} host {Host} is ignored.",
                endpoint.Scheme,
                endpoint.Host
            );
            return;
        }

        Task OnMessage(MqttApplicationMessageReceivedEventArgs args) =>
            HandleAsync(args, stoppingToken);
        client.ApplicationMessageReceivedAsync += OnMessage;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ConnectAsync(endpoint, stoppingToken);
                    logger.LogInformation(
                        "Simulated status listener subscribed to {Topic}.",
                        Topic
                    );
                    while (client.IsConnected)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                    }

                    logger.LogWarning("Simulated status listener disconnected; retrying.");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Simulated status listener failed; retrying.");
                }
                finally
                {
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
                            logger.LogWarning(
                                exception,
                                "Simulated status listener disconnect failed."
                            );
                        }
                    }
                }

                try
                {
                    await Task.Delay(ReconnectDelay, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            client.ApplicationMessageReceivedAsync -= OnMessage;
        }
    }

    private bool Regional =>
        options.Value.Scenario is "Regional" or "Partition" or "LongLink" or "Lithuania";
    private string Topic => $"pulsas/simulation/{(Regional ? "+" : options.Value.Region)}/+/status";

    private async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var connection = await client.ConnectAsync(
            new MqttClientOptionsBuilder()
                .WithClientId($"pulsas-status-{Guid.NewGuid():N}"[..23])
                .WithProtocolVersion(MqttProtocolVersion.V311)
                .WithCleanSession()
                .WithWebSocketServer(server => server.WithUri(endpoint.ToString()))
                .Build(),
            timeout.Token
        );
        if ((int)connection.ResultCode != 0)
        {
            throw new InvalidOperationException(
                $"MQTT connection refused: {connection.ResultCode}."
            );
        }

        var subscription = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(filter =>
                    filter
                        .WithTopic(Topic)
                        .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                )
                .Build(),
            timeout.Token
        );
        if (
            subscription.Items.Count != 1
            || subscription.Items.Any(item => (int)item.ResultCode > 2)
        )
        {
            throw new InvalidOperationException(
                "MQTT broker rejected the simulated status subscription."
            );
        }
    }

    private Task HandleAsync(
        MqttApplicationMessageReceivedEventArgs args,
        CancellationToken cancellationToken
    )
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        var message = args.ApplicationMessage;
        var region = Regional
            ? message.Topic.Split('/').ElementAtOrDefault(2)
            : options.Value.Region;
        if (region is null || Regional && !RegionalNetwork.Regions.Contains(region))
        {
            return Task.CompletedTask;
        }
        switch (snapshot.Apply(message.Topic, message.Payload.ToArray(), region))
        {
            case SimulatedStatusUpdate.Accepted accepted:
                logger.LogDebug(
                    "Simulated status for {PublicKey} accepted from {Topic}.",
                    accepted.Observer.PublicKey,
                    message.Topic
                );
                break;
            case SimulatedStatusUpdate.Rejected rejected:
                logger.LogWarning(
                    "Simulated status rejected on {Topic}: {Kind} ({Detail}).",
                    message.Topic,
                    rejected.Kind,
                    rejected.Detail
                );
                break;
        }

        return Task.CompletedTask;
    }

    private static bool IsLoopbackBroker(Uri endpoint) =>
        endpoint.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(endpoint.Host, out var address) && IPAddress.IsLoopback(address));

    public override void Dispose()
    {
        base.Dispose();
        client.Dispose();
    }
}
