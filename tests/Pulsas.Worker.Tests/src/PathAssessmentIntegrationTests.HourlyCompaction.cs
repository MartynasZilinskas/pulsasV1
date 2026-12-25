using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NodaTime;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Delivery;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    private static DummyMqttConsumer CreateMaintenanceConsumer(TestDatabase database) =>
        new(
            Options.Create(new DummyMqttOptions()),
            NullLogger<DummyMqttConsumer>.Instance,
            new ReportReceiver(database, Options.Create(database.Options))
        );

    // Wires the same decision managers the Worker runs. A test overrides only the
    // manager whose own ingestion or persistence it exercises; everything else keeps
    // the production composition and the shared removal policy.
    private static HourlyCompaction CreateHourlyCompaction(
        TestDatabase database,
        IClock clock,
        DummyMqttConsumer mqtt,
        Instant now,
        TrafficCompactionManager? traffic = null,
        TelemetryCompactionManager? telemetry = null,
        ObserverReportManager? reports = null
    ) =>
        new(
            clock,
            traffic ?? new TrafficCompactionManager(database, new(), database.Policy),
            new PacketRetentionManager(database, new()),
            Deletions(database, now),
            telemetry ?? new TelemetryCompactionManager(database, new()),
            reports ?? new ObserverReportManager(database, clock),
            new ObserverReceptionManager(database, clock, new()),
            RepeaterActivityDetector(database, clock),
            ForwardingDeclineDetector(database, clock),
            NewLinkDeclineDetector(database, clock),
            NewDistantLinkDetector(database, clock),
            NewNightGapDetector(database, clock),
            NewPropagationDetector(database, clock),
            new RoutingLoopManager(database, clock, database.Policy),
            new ResolutionDeclineManager(database, clock, database.Policy),
            new RouteChangeManager(database, clock, database.Policy),
            mqtt,
            NullLogger<HourlyCompaction>.Instance
        );
}
