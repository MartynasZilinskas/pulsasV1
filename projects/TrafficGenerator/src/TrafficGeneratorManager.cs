using System.Collections.Immutable;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Pulsas.TrafficGenerator.Simulation;
using static Pulsas.TrafficGenerator.ITrafficGeneratorManager;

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
    private Task<TrafficStatus>? run;
    private TrafficGeneratorOptions? lastRun;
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

            if (run is { IsCompleted: false })
            {
                return Status;
            }

            return Launch(options.Value, null);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public Task<Either<RunError, TrafficStatus>> RunAsync(
        RunScenario request,
        CancellationToken cancellationToken
    ) =>
        StartSelectedAsync(
            options.Value with
            {
                Scenario = request.Scenario,
                Rounds = request.Rounds,
                IntervalMilliseconds = request.IntervalMilliseconds,
                Speed = request.Speed,
                MaxReportsPerSecond = request.MaxReportsPerSecond,
                Seed = request.Seed,
                Continuous = request.Continuous,
                Interactive = true,
                StartAt = null,
                Inventory = request.Scenario == "Custom" ? options.Value.Inventory : null,
            },
            cancellationToken
        );

    public Task<Either<RunError, TrafficStatus>> ReplayAsync(CancellationToken cancellationToken) =>
        StartSelectedAsync(null, cancellationToken);

    private async Task<Either<RunError, TrafficStatus>> StartSelectedAsync(
        TrafficGeneratorOptions? selected,
        CancellationToken cancellationToken
    )
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (!options.Value.LocalBroker)
            {
                return Either<RunError, TrafficStatus>.Left(RunError.LocalBrokerRequired);
            }
            if (shuttingDown)
            {
                return Either<RunError, TrafficStatus>.Left(RunError.ShuttingDown);
            }
            if (run is { IsCompleted: false })
            {
                return Either<RunError, TrafficStatus>.Left(RunError.AlreadyRunning);
            }
            if ((selected ?? lastRun) is not { } config)
            {
                return Either<RunError, TrafficStatus>.Left(RunError.NothingToReplay);
            }
            if (!config.IsValid())
            {
                return Either<RunError, TrafficStatus>.Left(RunError.InvalidSettings);
            }
            if (
                config.Scenario == "Kaunas"
                && (
                    !KaunasFixture.SupportsRunPacing(config)
                    || config.Interactive && config.Speed != 1
                )
            )
            {
                return Either<RunError, TrafficStatus>.Left(RunError.InvalidKaunasPacing);
            }

            var regions = config.ReceivingRegions;
            if (
                regions.Length > 0
                && (
                    config.Scenario is "Regional" or "Partition" or "LongLink" or "Lithuania"
                        ? !RegionalNetwork.Regions.All(regions.Contains)
                        : !regions.Contains(config.Region)
                )
            )
            {
                return Either<RunError, TrafficStatus>.Left(RunError.MissingWorkerRegion);
            }

            NetworkScenario? network;
            try
            {
                network = config.Scenario == "Kaunas" ? null : new NetworkScenario(config);
            }
            catch (Exception ex)
                when (config.Scenario == "Custom"
                    && ex
                        is IOException
                            or UnauthorizedAccessException
                            or JsonException
                            or ArgumentException
                            or FormatException
                            or InvalidDataException
                )
            {
                return Either<RunError, TrafficStatus>.Left(RunError.InvalidInventory);
            }
            return Launch(config, network);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private TrafficStatus Launch(TrafficGeneratorOptions config, NetworkScenario? prepared)
    {
        runCancellation?.Dispose();
        runCancellation = new();
        var token = runCancellation.Token;
        lastRun = config;
        var initial = new TrafficStatus(
            "Running",
            Guid.NewGuid(),
            Scenario: config.Scenario,
            Seed: config.Seed,
            Rounds: config.Rounds,
            Continuous: config.Continuous,
            IntervalMilliseconds: config.IntervalMilliseconds,
            Speed: config.Speed,
            MaxReportsPerSecond: config.Bounded ? config.MaxReportsPerSecond : 0,
            Connected: client.IsConnected
        );
        lock (statusLock)
        {
            status = initial;
        }
        run = Task.Run(() => PublishAsync(config, prepared, token), CancellationToken.None);
        return initial;
    }

    public async Task<TrafficStatus> StopAsync(CancellationToken cancellationToken)
    {
        var pending = await CancelAsync(false, cancellationToken);
        // Once accepted, a disconnected HTTP caller must not abandon cleanup.
        return await pending;
    }

    private async Task<Task<TrafficStatus>> CancelAsync(
        bool shutdown,
        CancellationToken cancellationToken
    )
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            shuttingDown |= shutdown;
            if (run is { IsCompleted: false })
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
            return run ?? Task.FromResult(Status);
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

    private async Task<TrafficStatus> PublishAsync(
        TrafficGeneratorOptions config,
        NetworkScenario? network,
        CancellationToken stopToken
    )
    {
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
        long previousOrigins = 0;
        long previousRounds = 0;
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
                network ??= new NetworkScenario(config);
            }
            observers = network?.Observers
                ?? fixture!.CreateObservers(config.ObserverCount, cancellationToken);
            if (!client.IsConnected)
            {
                await ConnectAsync(cancellationToken);
            }

            var random = config.Interactive ? new Random(config.Seed) : Random.Shared;
            do
            {
                var cycleStart = clock.GetTimestamp();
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
                        ?? fixture!.RunAsync(config, TimeProvider.System, random, cancellationToken)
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
                                CompletedRounds = Math.Max(
                                    status.CompletedRounds,
                                    previousRounds + completedRounds
                                ),
                            };
                        }
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                previousRounds += config.Rounds;
                lock (statusLock)
                {
                    status = status with
                    {
                        CompletedRounds = previousRounds,
                        CompletedCycles = status.CompletedCycles + 1,
                        OriginEvents =
                            previousOrigins + (network?.OriginEvents ?? fixture!.OriginEvents),
                    };
                }
                if (!config.Continuous)
                {
                    break;
                }

                // Do not spin on an unheard cycle or emit identical second-resolution timestamps.
                limit.CancelAfter(Timeout.InfiniteTimeSpan);
                var cadence = TimeSpan.FromMilliseconds(
                    Math.Max(1000, config.IntervalMilliseconds / config.Speed)
                );
                var remaining = cadence - clock.GetElapsedTime(cycleStart);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                limit.CancelAfter(TimeSpan.FromSeconds(config.DurationSeconds));
                if (network is not null)
                {
                    var previous = network;
                    network = previous.NextCycle();
                    previousOrigins += previous.OriginEvents;
                    previous.Dispose();
                }
                else
                {
                    previousOrigins += fixture!.OriginEvents;
                    fixture.Dispose();
                    fixture = new KaunasFixture();
                }
            } while (true);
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
            var origins = previousOrigins + (network?.OriginEvents ?? fixture?.OriginEvents ?? 0);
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
                };
            }
        }
        return Status;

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
                            OriginEvents =
                                previousOrigins + (network?.OriginEvents ?? fixture!.OriginEvents),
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
