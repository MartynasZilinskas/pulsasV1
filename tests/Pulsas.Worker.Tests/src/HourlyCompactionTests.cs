using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Funcky;
using Funcky.Monads;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Analytics.IObserverReportManager;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;
using static Pulsas.PacketProcessing.Contracts.Nodes.IIdentityDeletionManager;

namespace Pulsas.Worker.Tests;

// Runs the Worker's real HourlyCompaction offline. Only the report timer's provider is
// substituted, so the detector order under test is the composed production order.
public class HourlyCompactionTests
{
    private static readonly Instant Start = Instant.FromUtc(2026, 12, 25, 12, 0);

    private const string DetectorTrace =
        "receptions,repeaters,forwarding,links,distant,propagation,routes,nights,loops,resolution";
    private const string WithoutRoutes =
        "receptions,repeaters,forwarding,links,distant,propagation,nights,loops,resolution";
    private const string WithoutPropagation =
        "receptions,repeaters,forwarding,links,distant,nights,loops,resolution";

    [Theory]
    [InlineData(null, DetectorTrace)]
    [InlineData("forwarding", DetectorTrace)]
    [InlineData("links", WithoutRoutes)]
    [InlineData("distant", WithoutPropagation)]
    [InlineData("propagation", WithoutRoutes)]
    public async Task Detector_failure_keeps_unrelated_checks_and_gates_dependents(
        string? failing,
        string expected
    )
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var fixture = new WorkerFixture(failing: failing);
        await fixture.Worker.StartAsync(deadline.Token);
        try
        {
            await fixture.Completed.Task.WaitAsync(deadline.Token);
            Assert.Equal(expected, string.Join(",", fixture.Events));
        }
        finally
        {
            await fixture.Worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("links", "distant")]
    [InlineData("distant", "propagation")]
    [InlineData("propagation", "routes")]
    public async Task Reports_check_each_minute_while_maintenance_is_blocked(
        string blocked,
        string next
    )
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fixture = new WorkerFixture(blocked: blocked, release: release.Task);
        await fixture.Worker.StartAsync(deadline.Token);
        try
        {
            var first = await fixture.Reports.Checks.ReadAsync(deadline.Token);
            Assert.Equal(Start, first.Now);
            Assert.False(first.IngestionFailed);
            Assert.Null(first.IngestionFailedSince);
            Assert.Equal(new[] { "KUN", "VNO" }, first.ReceivingRegions.ToArray());

            await fixture.Blocked.Task.WaitAsync(deadline.Token);
            var second = await AdvanceMinuteAsync(fixture, deadline.Token);
            Assert.Equal(Start + Duration.FromMinutes(1), second.Now);
            Assert.DoesNotContain(next, fixture.Events);
            Assert.DoesNotContain("routes", fixture.Events);

            var third = await AdvanceMinuteAsync(fixture, deadline.Token);
            Assert.Equal(Start + Duration.FromMinutes(2), third.Now);
            Assert.Equal(TimeSpan.FromMinutes(1), fixture.Clock.DueTime);
            Assert.Equal(TimeSpan.FromMinutes(1), fixture.Clock.Period);

            release.TrySetResult();
            await fixture.Completed.Task.WaitAsync(deadline.Token);
            Assert.Equal(DetectorTrace, string.Join(",", fixture.Events));
        }
        finally
        {
            release.TrySetResult();
            await fixture.Worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Report_exception_keeps_the_minute_check_and_hourly_maintenance_running()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var fixture = new WorkerFixture(
            reportFailure: new InvalidOperationException("report check failed")
        );
        await fixture.Worker.StartAsync(deadline.Token);
        try
        {
            var first = await fixture.Reports.Checks.ReadAsync(deadline.Token);
            Assert.Equal(Start, first.Now);

            await fixture.Completed.Task.WaitAsync(deadline.Token);
            Assert.Equal(DetectorTrace, string.Join(",", fixture.Events));

            var second = await AdvanceMinuteAsync(fixture, deadline.Token);
            Assert.Equal(Start + Duration.FromMinutes(1), second.Now);
            Assert.False(fixture.Worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await fixture.Worker.StopAsync(CancellationToken.None);
        }
    }

    private static ValueTask<Check> AdvanceMinuteAsync(
        WorkerFixture fixture,
        CancellationToken cancellationToken
    )
    {
        fixture.Clock.AdvanceMinute();
        return fixture.Reports.Checks.ReadAsync(cancellationToken);
    }

    private class WorkerFixture : IDisposable
    {
        public WorkerFixture(
            string? failing = null,
            string? blocked = null,
            Task? release = null,
            Exception? reportFailure = null
        )
        {
            Mqtt = new(
                Options.Create(
                    new DummyMqttOptions { Region = "KUN", AdditionalRegions = ["VNO"] }
                ),
                NullLogger<DummyMqttConsumer>.Instance,
                new IgnoredReports()
            );
            Reports = new(reportFailure);

            Detector Create(string name) =>
                new(name, this, name == failing, name == blocked ? release : null);

            Worker = new HourlyCompaction(
                Clock,
                new Traffic(),
                new Packets(),
                new Identities(Completed),
                new Telemetry(),
                Reports,
                Create("receptions"),
                Create("repeaters"),
                Create("forwarding"),
                Create("links"),
                Create("distant"),
                Create("nights"),
                Create("propagation"),
                Create("loops"),
                Create("resolution"),
                Create("routes"),
                Mqtt,
                NullLogger<HourlyCompaction>.Instance
            )
            {
                Time = Clock,
            };
        }

        public ManualClock Clock { get; } = new();
        public ConcurrentQueue<string> Events { get; } = new();
        public TaskCompletionSource Blocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReportChecks Reports { get; }
        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DummyMqttConsumer Mqtt { get; }
        public HourlyCompaction Worker { get; }

        public void Dispose()
        {
            Worker.Dispose();
            Mqtt.Dispose();
        }
    }

    private class ManualClock : TimeProvider, IClock
    {
        private long ticks = Start.ToUnixTimeTicks();

        public Instant GetCurrentInstant() =>
            Instant.FromUnixTimeTicks(Interlocked.Read(ref ticks));

        private ControlledTimer? timer;

        public TimeSpan DueTime { get; private set; }
        public TimeSpan Period { get; private set; }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            DueTime = dueTime;
            Period = period;
            timer = new(callback, state);
            return timer;
        }

        public void AdvanceMinute()
        {
            Interlocked.Add(ref ticks, TimeSpan.TicksPerMinute);
            if (timer is null)
            {
                throw new InvalidOperationException("The report timer was not created.");
            }
            timer.Fire();
        }

        private class ControlledTimer(TimerCallback callback, object? state) : ITimer
        {
            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private class Detector(string name, WorkerFixture fixture, bool fail, Task? block)
        : IObserverReceptionManager,
            IRepeaterActivityManager,
            IForwardingDeclineManager,
            ILinkDeclineManager,
            IDistantLinkManager,
            INightGapManager,
            IPropagationManager,
            IRoutingLoopManager,
            IResolutionDeclineManager,
            IRouteChangeManager
    {
        public async Task CheckAsync(Instant now, CancellationToken cancellationToken)
        {
            fixture.Events.Enqueue(name);
            if (block is not null)
            {
                fixture.Blocked.TrySetResult();
                await block.WaitAsync(cancellationToken);
            }
            if (fail)
            {
                throw new InvalidOperationException($"{name} failed.");
            }
        }
    }

    private class ReportChecks(Exception? failure) : IObserverReportManager
    {
        private readonly Channel<Check> checks = Channel.CreateUnbounded<Check>();

        public ChannelReader<Check> Checks => checks.Reader;

        public Task CheckAsync(Check input, CancellationToken cancellationToken)
        {
            _ = checks.Writer.TryWrite(input);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private class Traffic : ITrafficCompactionManager
    {
        public Task<ImmutableArray<Instant>> PendingAsync(
            Run run,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<Instant>.Empty);

        public Task BackfillLoopsAsync(Run run, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ImmutableArray<Instant>> PendingQualityAsync(
            Run run,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<Instant>.Empty);

        public Task<bool> BackfillQualityAsync(Hour hour, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<ImmutableArray<Instant>> PendingLinksAsync(
            Run run,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<Instant>.Empty);

        public Task<bool> BackfillLinksAsync(Hour hour, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<Outcome> CompactAsync(Hour hour, CancellationToken cancellationToken) =>
            Task.FromResult(Outcome.Completed);

        public Task<int> ExpireAsync(Run run, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    private class Packets : IPacketRetentionManager
    {
        public Task<IPacketRetentionManager.Result> CleanAsync(
            IPacketRetentionManager.Run run,
            CancellationToken cancellationToken
        ) => Task.FromResult(new IPacketRetentionManager.Result(0, 0));
    }

    private class Identities(TaskCompletionSource completed) : IIdentityDeletionManager
    {
        public Task<Either<Refused, Report>> DeleteAsync(
            Request request,
            CancellationToken cancellationToken
        ) =>
            Task.FromException<Either<Refused, Report>>(
                new NotSupportedException("Hourly maintenance does not delete identities.")
            );

        public Task<Expiry> ExpireAsync(Instant now, CancellationToken cancellationToken)
        {
            completed.TrySetResult();
            return Task.FromResult(new Expiry(0, 0));
        }
    }

    private class Telemetry : ITelemetryCompactionManager
    {
        public Task<ImmutableArray<Guid>> PendingAsync(
            ITelemetryCompactionManager.Run run,
            CancellationToken cancellationToken
        ) => Task.FromResult(ImmutableArray<Guid>.Empty);

        public Task<ITelemetryCompactionManager.Result> MaintainAsync(
            ITelemetryCompactionManager.Target target,
            CancellationToken cancellationToken
        ) => Task.FromResult(new ITelemetryCompactionManager.Result(0, 0, 0, 0));
    }

    private class IgnoredReports : IReportReceiver
    {
        public Task<Unit> ReceiveReportAsync(
            IReportReceiver.ReceiveReportInput input,
            CancellationToken cancellationToken
        ) => Task.FromResult(Unit.Value);
    }
}
