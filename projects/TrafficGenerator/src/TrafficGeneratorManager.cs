using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Pulsas.TrafficGenerator.Simulation;

namespace Pulsas.TrafficGenerator;

public class TrafficGeneratorManager(
    IOptions<TrafficGeneratorOptions> options,
    ILogger<TrafficGeneratorManager> logger
) : ITrafficGeneratorManager, IHostedService, IDisposable
{
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    private readonly object statusLock = new();
    private TrafficStatus status = new(
        "Idle",
        Scenario: options.Value.Scenario,
        Seed: options.Value.Seed
    );
    private CancellationTokenSource? runCancellation;
    private Task run = Task.CompletedTask;
    private bool shuttingDown;

    public TrafficStatus Status
    {
        get
        {
            lock (statusLock)
            {
                return status with { Connected = client.IsConnected };
            }
        }
    }

    public async Task<TrafficStatus> StartAsync(CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (shuttingDown)
            {
                throw new InvalidOperationException("Traffic generator is shutting down.");
            }

            if (!run.IsCompleted)
            {
                return Status;
            }

            runCancellation?.Dispose();
            runCancellation = new();
            var token = runCancellation.Token;
            var initial = new TrafficStatus(
                "Running",
                Guid.NewGuid(),
                Scenario: options.Value.Scenario,
                Seed: options.Value.Seed
            );
            lock (statusLock)
            {
                status = initial;
            }

            run = Task.Run(() => PublishAsync(token), CancellationToken.None);
            return Status;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task<TrafficStatus> StopAsync(CancellationToken cancellationToken)
    {
        var pending = await CancelAsync(false, cancellationToken);
        // Once accepted, a disconnected HTTP caller must not abandon cleanup.
        await pending;
        return Status;
    }

    private async Task<Task> CancelAsync(bool shutdown, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            shuttingDown |= shutdown;
            if (!run.IsCompleted)
            {
                lock (statusLock)
                {
                    if (status.State == "Running")
                    {
                        status = status with { State = "Stopping" };
                    }
                }

                runCancellation!.Cancel();
            }
            return run;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ConnectAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            lock (statusLock)
            {
                status = status with { State = "Failed", Error = exception.GetType().Name };
            }

            logger.LogError(exception, "Initial MQTT connection failed; Start traffic can retry.");
        }
    }

    async Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        var pending = await CancelAsync(true, CancellationToken.None);
        await pending.WaitAsync(cancellationToken);
        if (client.IsConnected)
        {
            using var timeout = OperationTimeout(cancellationToken);
            await client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token);
        }
    }

    private async Task PublishAsync(CancellationToken stopToken)
    {
        var config = options.Value;
        var statusPrefix =
            config.SimulatedStatus || (config.Scenario != "Kaunas" && !config.LocalBroker)
                ? "pulsas/simulation"
                : "meshcore";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        if (config.Bounded)
        {
            limit.CancelAfter(TimeSpan.FromSeconds(config.DurationSeconds));
        }
        var cancellationToken = limit.Token;
        var clock = TimeProvider.System;
        long? lastPublish = null;
        var observers = ImmutableArray<ObserverIdentity>.Empty;
        var terminalState = "Completed";
        string? error = null;
        KaunasFixture? fixture = null;
        NetworkScenario? network = null;
        try
        {
            if (config.Scenario == "Kaunas" && !KaunasFixture.SupportsRunPacing(config))
            {
                throw new InvalidOperationException(
                    "TrafficGenerator pacing must allow five repeater introductions and five chat turns with 1–2 second jitter."
                );
            }
            if (config.Scenario == "Kaunas")
            {
                fixture = new KaunasFixture();
            }
            else
            {
                network = new NetworkScenario(config);
            }
            observers = network?.Observers
                ?? fixture!.CreateObservers(config.ObserverCount, cancellationToken);
            if (!client.IsConnected)
            {
                await ConnectAsync(cancellationToken);
            }

            for (var index = 0; index < observers.Length; index++)
            {
                var observer = observers[index];
                await PublishReportAsync(
                    observer,
                    "status",
                    ObserverReports.Status(
                        observer,
                        network?.InitiallyReporting(index) == false ? "offline" : "online",
                        DateTimeOffset.UtcNow
                    ),
                    cancellationToken
                );
            }

            await foreach (
                var report in network?.RunAsync(TimeProvider.System, cancellationToken)
                    ?? fixture!.RunAsync(
                        config,
                        TimeProvider.System,
                        Random.Shared,
                        cancellationToken
                    )
            )
            {
                var observer = observers[report.ObserverIndex];
                if (config.Bounded && report.Status is null)
                {
                    if (lastPublish is long previous)
                    {
                        var wait =
                            TimeSpan.FromSeconds(1d / config.MaxReportsPerSecond)
                            - clock.GetElapsedTime(previous);
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(
                                (int)Math.Ceiling(wait.TotalMilliseconds),
                                cancellationToken
                            );
                        }
                    }
                    lastPublish = clock.GetTimestamp();
                }
                await PublishReportAsync(
                    observer,
                    report.Status is null ? "packets" : "status",
                    report.Status is string state
                            ? ObserverReports.Status(observer, state, DateTimeOffset.UtcNow)
                        : config.Scenario == "Faults" ? FaultTraffic.Report(observer, report)
                        : ObserverReports.Packet(
                            observer,
                            report.Raw,
                            report.Timestamp ?? DateTimeOffset.UtcNow,
                            report.Rssi,
                            report.Snr
                        ),
                    cancellationToken
                );

                if (report.CompletedRounds is { } completedRounds)
                {
                    lock (statusLock)
                    {
                        status = status with
                        {
                            CompletedRounds = Math.Max(status.CompletedRounds, completedRounds),
                        };
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            terminalState = stopToken.IsCancellationRequested ? "Stopped" : "DurationLimit";
        }
        catch (Exception exception)
        {
            terminalState = "Failed";
            error = exception.GetType().Name;
            logger.LogError(exception, "Traffic generation failed ({ErrorType}).", error);
        }
        finally
        {
            // An origin can lose every outgoing link and produce no reports.
            var origins = network?.OriginEvents ?? fixture?.OriginEvents ?? 0;
            network?.Dispose();
            fixture?.Dispose();
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (client.IsConnected)
                {
                    foreach (var observer in observers)
                    {
                        await PublishReportAsync(
                            observer,
                            "status",
                            ObserverReports.Status(observer, "offline", DateTimeOffset.UtcNow),
                            cleanup.Token
                        );
                    }
                }
            }
            catch (Exception exception)
            {
                terminalState = "Failed";
                error ??= exception.GetType().Name;
                logger.LogWarning(
                    exception,
                    "Traffic cleanup failed ({ErrorType}).",
                    exception.GetType().Name
                );
            }
            lock (statusLock)
            {
                status = status with
                {
                    State = terminalState,
                    Error = error,
                    Failures = error is null ? 0 : 1,
                    OriginEvents = origins,
                    CompletedRounds =
                        terminalState == "Completed" ? config.Rounds : status.CompletedRounds,
                };
            }
        }

        async Task PublishReportAsync(
            ObserverIdentity observer,
            string kind,
            byte[] payload,
            CancellationToken token
        )
        {
            using var timeout = OperationTimeout(token);
            var prefix = kind == "status" ? statusPrefix : "meshcore";
            var result = await client.PublishAsync(
                new MqttApplicationMessageBuilder()
                    .WithTopic(
                        $"{prefix}/{observer.Region ?? config.Region}/{observer.PublicKey}/{kind}"
                    )
                    .WithPayload(payload)
                    .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)config.Qos)
                    .WithRetainFlag(false)
                    .Build(),
                timeout.Token
            );
            if ((int)result.ReasonCode >= 128)
            {
                throw new InvalidOperationException($"MQTT publish failed: {result.ReasonCode}.");
            }

            lock (statusLock)
            {
                status =
                    kind == "packets"
                        ? status with
                        {
                            PublishedPacketReports = status.PublishedPacketReports + 1,
                            OriginEvents = network?.OriginEvents ?? fixture!.OriginEvents,
                        }
                        : status with
                        {
                            PublishedStatusReports = status.PublishedStatusReports + 1,
                        };
            }
        }
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var timeout = OperationTimeout(cancellationToken);
        var clientOptions = new MqttClientOptionsBuilder()
            .WithClientId($"pulsas-{Guid.NewGuid():N}"[..23])
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithWebSocketServer(server => server.WithUri(options.Value.Endpoint))
            .Build();
        var result = await client.ConnectAsync(clientOptions, timeout.Token);
        if ((int)result.ResultCode != 0)
        {
            throw new InvalidOperationException($"MQTT connection refused: {result.ResultCode}.");
        }
    }

    private static CancellationTokenSource OperationTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return timeout;
    }

    public void Dispose()
    {
        client.Dispose();
        runCancellation?.Dispose();
        lifecycle.Dispose();
        GC.SuppressFinalize(this);
    }
}
