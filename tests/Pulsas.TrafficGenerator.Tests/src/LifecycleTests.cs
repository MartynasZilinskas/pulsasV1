using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using static Pulsas.TrafficGenerator.ITrafficGeneratorManager;

namespace Pulsas.TrafficGenerator.Tests;

public class LifecycleTests
{
    [Fact]
    public async Task Rejected_scenarios_never_replace_the_last_accepted_settings()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var startup = new TrafficGeneratorOptions
        {
            Endpoint = $"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mqtt",
            ReceivingRegions = ["VNO"],
            Scenario = "Repeater",
        };
        using var manager = new TrafficGeneratorManager(
            Options.Create(startup),
            NullLogger<TrafficGeneratorManager>.Instance
        );
        Assert.Equal(
            RunError.NothingToReplay,
            (await manager.ReplayAsync(token)).Match(
                left: e => e,
                right: _ => throw new InvalidOperationException()
            )
        );
        var request = new RunScenario("Outages", Seed: 97, Continuous: true);
        var first = (await manager.RunAsync(request, token)).Match(
            left: e => throw new InvalidOperationException(e.ToString()),
            right: s => s
        );
        using var connection = await listener.AcceptTcpClientAsync(token);
        Assert.Equal(first.RunId, (await manager.StartAsync(token)).RunId);
        await Reject(request, RunError.AlreadyRunning);
        Assert.Equal(
            RunError.AlreadyRunning,
            (await manager.ReplayAsync(token)).Match(
                left: e => e,
                right: _ => throw new InvalidOperationException()
            )
        );
        var stops = await Task.WhenAll(manager.StopAsync(token), manager.StopAsync(token));
        Assert.All(stops, status => Assert.Equal("Stopped", status.State));
        Assert.Equal(stops[0], stops[1]);

        await Reject(new("Lithuania"), RunError.MissingWorkerRegion);
        await Reject(new("Kaunas", Speed: 2), RunError.InvalidKaunasPacing);
        await Reject(new("Kaunas", Rounds: 1), RunError.InvalidKaunasPacing);
        await Reject(new("Custom"), RunError.InvalidSettings);
        await Reject(new("Unknown"), RunError.InvalidSettings);
        await Reject(request with { Rounds = 1001 }, RunError.InvalidSettings);
        await Reject(request with { IntervalMilliseconds = 999 }, RunError.InvalidSettings);
        await Reject(request with { IntervalMilliseconds = 3_600_001 }, RunError.InvalidSettings);
        await Reject(request with { MaxReportsPerSecond = 101 }, RunError.InvalidSettings);
        await Reject(request with { Speed = double.NaN }, RunError.InvalidSettings);
        Assert.Equal(first.RunId, manager.Status.RunId);
        var replay = (await manager.ReplayAsync(token)).Match(
            left: e => throw new InvalidOperationException(e.ToString()),
            right: s => s
        );
        Assert.NotEqual(first.RunId, replay.RunId);
        Assert.Equal(first with { RunId = replay.RunId }, replay);
        await manager.StopAsync(token);
        Assert.Equal(startup.Scenario, (await manager.StartAsync(token)).Scenario);
        await ((IHostedService)manager).StopAsync(token);
        await Reject(request, RunError.ShuttingDown);

        async Task Reject(RunScenario selection, RunError expected) =>
            Assert.Equal(
                expected,
                (await manager.RunAsync(selection, token)).Match(
                    left: e => e,
                    right: _ => throw new InvalidOperationException()
                )
            );
    }

    [Fact]
    public async Task Continuous_run_does_not_retry_after_a_cycle_timeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        using var manager = new TrafficGeneratorManager(
            Options.Create(
                new TrafficGeneratorOptions
                {
                    Endpoint = $"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mqtt",
                    DurationSeconds = 1,
                }
            ),
            NullLogger<TrafficGeneratorManager>.Instance
        );
        await manager.RunAsync(new("Repeater", Continuous: true), token);
        using var connection = await listener.AcceptTcpClientAsync(token);
        await WaitForTerminalStateAsync(manager, token);
        Assert.Equal("DurationLimit", manager.Status.State);
        Assert.Equal(0, manager.Status.CompletedCycles);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Stalled_connect_times_out_as_failure_but_explicit_stop_and_shutdown_cancel_it()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mqtt";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        foreach (var action in new[] { "timeout", "stop", "shutdown" })
        {
            using var manager = new TrafficGeneratorManager(
                Options.Create(
                    new TrafficGeneratorOptions { Endpoint = endpoint, ObserverCount = 1 }
                ),
                NullLogger<TrafficGeneratorManager>.Instance
            );
            await manager.StartAsync(deadline.Token);
            // Accept TCP but deliberately never complete the WebSocket handshake.
            using var connection = await listener.AcceptTcpClientAsync(deadline.Token);
            if (action == "timeout")
            {
                await WaitForTerminalStateAsync(manager, deadline.Token);

                Assert.Equal("Failed", manager.Status.State);
                Assert.NotNull(manager.Status.Error);
            }
            else if (action == "stop")
            {
                using var requester = new CancellationTokenSource();
                var stop = manager.StopAsync(requester.Token);
                requester.Cancel();
                Assert.Equal("Stopped", (await stop.WaitAsync(deadline.Token)).State);
            }
            else
            {
                await ((IHostedService)manager).StopAsync(deadline.Token);
                Assert.Equal("Stopped", manager.Status.State);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    manager.StartAsync(deadline.Token)
                );
            }
            Assert.Equal(0, manager.Status.PublishedPacketReports);
        }
    }

    private static async Task WaitForTerminalStateAsync(
        TrafficGeneratorManager manager,
        CancellationToken cancellationToken
    )
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (manager.Status.State == "Running")
        {
            await timer.WaitForNextTickAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Shutdown_cancels_an_accepted_run_and_rejects_later_starts()
    {
        using var manager = new TrafficGeneratorManager(
            Options.Create(
                new TrafficGeneratorOptions { Endpoint = "not a URI", ObserverCount = 1 }
            ),
            NullLogger<TrafficGeneratorManager>.Instance
        );
        Assert.Equal("Idle", manager.Status.State);
        Assert.Equal("Idle", (await manager.StopAsync(CancellationToken.None)).State);
        await manager.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ((IHostedService)manager).StopAsync(timeout.Token);
        Assert.Contains(manager.Status.State, new[] { "Stopped", "Failed" });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.StartAsync(CancellationToken.None)
        );
    }

    [Fact]
    public async Task Invalid_transport_failure_is_terminal_and_restartable()
    {
        // Direct manager construction bypasses host configuration validation to
        // exercise a real transport setup failure without contacting a broker.
        using var manager = new TrafficGeneratorManager(
            Options.Create(
                new TrafficGeneratorOptions
                {
                    Scenario = "Kaunas",
                    Endpoint = "not a URI",
                    ObserverCount = 1,
                }
            ),
            NullLogger<TrafficGeneratorManager>.Instance
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await manager.StartAsync(timeout.Token);
        await WaitForTerminalStateAsync(manager, timeout.Token);

        Assert.Equal("Failed", manager.Status.State);
        Assert.NotNull(manager.Status.Error);
        Assert.Equal(0, manager.Status.PublishedPacketReports);
        Assert.Equal("Failed", (await manager.StopAsync(timeout.Token)).State);
        var second = await manager.StartAsync(timeout.Token);
        Assert.NotEqual(first.RunId, second.RunId);
        await ((IHostedService)manager).StopAsync(timeout.Token);
    }
}
