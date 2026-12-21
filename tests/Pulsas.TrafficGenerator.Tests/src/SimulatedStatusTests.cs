using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pulsas.TrafficGenerator.Simulation;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class SimulatedStatusTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly string Key = new('a', 64);

    [Fact]
    public void Accepts_contract_report_and_projects_device_metadata()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));

        var accepted = AssertAccepted(
            snapshot.Apply(Topic(Key), Report(Key, "online", Now), "VNO")
        );

        Assert.Equal(Key, accepted.Observer.PublicKey);
        Assert.Equal("synthetic-observer-1", accepted.Observer.Name);
        Assert.Equal("rak4631", accepted.Observer.Model);
        Assert.Equal("1.2.3-test", accepted.Observer.FirmwareVersion);
        Assert.Equal("VNO", accepted.Observer.Region);
        Assert.Equal(Now, accepted.Observer.Timestamp);
        Assert.Equal("online", accepted.Observer.State);
        Assert.Equal(accepted.Observer, Assert.Single(snapshot.Read()));
    }

    [Fact]
    public void Rejects_foreign_namespaces_regions_and_identities()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));

        AssertRejected(
            SimulatedStatusRejectionKind.Topic,
            snapshot,
            $"meshcore/VNO/{Key}/status",
            Report(Key, "online", Now)
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Topic,
            snapshot,
            Topic(Key, "KUN"),
            Report(Key, "online", Now)
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Identity,
            snapshot,
            Topic(new string('A', 64)),
            Report(new string('A', 64), "online", Now)
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Identity,
            snapshot,
            Topic(new string('b', 64)),
            Report(Key, "online", Now)
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Identity,
            snapshot,
            Topic("not-a-public-key"),
            Report("not-a-public-key", "online", Now)
        );
        Assert.Empty(snapshot.Read());
    }

    [Fact]
    public void Rejects_malformed_incomplete_and_oversized_reports()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));

        AssertRejected(
            SimulatedStatusRejectionKind.Payload,
            snapshot,
            Topic(Key),
            Encoding.UTF8.GetBytes("not json")
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Payload,
            snapshot,
            Topic(Key),
            Encoding.UTF8.GetBytes("[]")
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Payload,
            snapshot,
            Topic(Key),
            Encoding.UTF8.GetBytes("{}")
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Payload,
            snapshot,
            Topic(Key),
            Encoding.UTF8.GetBytes(new string(' ', 4097))
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Payload,
            snapshot,
            Topic(Key),
            Json(
                $$"""{"status":"online","timestamp":"{{Now:O}}","origin":"synthetic-observer-1","origin_id":"{{Key}}","model":"synthetic","firmware_version":1}"""
            )
        );
        AssertRejected(
            SimulatedStatusRejectionKind.State,
            snapshot,
            Topic(Key),
            Json(
                $$"""{"status":"stale","timestamp":"{{Now:O}}","origin":"synthetic-observer-1","origin_id":"{{Key}}","model":"synthetic","firmware_version":"pulsas-generator-1"}"""
            )
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Timestamp,
            snapshot,
            Topic(Key),
            Json(
                $$"""{"status":"online","timestamp":"yesterday","origin":"synthetic-observer-1","origin_id":"{{Key}}","model":"synthetic","firmware_version":"pulsas-generator-1"}"""
            )
        );
        Assert.Empty(snapshot.Read());
    }

    [Fact]
    public void Rejects_far_future_reports()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));

        AssertRejected(
            SimulatedStatusRejectionKind.Future,
            snapshot,
            Topic(Key),
            Report(Key, "online", Now.AddMinutes(6))
        );
        AssertAccepted(snapshot.Apply(Topic(Key), Report(Key, "online", Now.AddMinutes(5)), "VNO"));
    }

    [Fact]
    public void Rejects_duplicate_and_older_reports_without_overwriting_newer_state()
    {
        var clock = new ManualTime(Now);
        var snapshot = new SimulatedStatusSnapshot(clock);
        AssertAccepted(snapshot.Apply(Topic(Key), Report(Key, "online", Now), "VNO"));

        AssertRejected(
            SimulatedStatusRejectionKind.Older,
            snapshot,
            Topic(Key),
            Report(Key, "offline", Now.AddSeconds(-1))
        );
        AssertRejected(
            SimulatedStatusRejectionKind.Duplicate,
            snapshot,
            Topic(Key),
            Report(Key, "offline", Now)
        );

        clock.UtcNow = Now.AddSeconds(30);
        var accepted = AssertAccepted(
            snapshot.Apply(Topic(Key), Report(Key, "offline", Now.AddSeconds(30)), "VNO")
        );

        Assert.Equal("offline", accepted.Observer.State);
        AssertRejected(
            SimulatedStatusRejectionKind.Older,
            snapshot,
            Topic(Key),
            Report(Key, "online", Now.AddSeconds(20))
        );
        Assert.Equal("offline", Assert.Single(snapshot.Read()).State);
    }

    [Fact]
    public void Marks_unrefreshed_online_reports_stale_but_keeps_disconnects_offline()
    {
        var clock = new ManualTime(Now);
        var snapshot = new SimulatedStatusSnapshot(clock);
        AssertAccepted(snapshot.Apply(Topic(Key), Report(Key, "online", Now), "VNO"));

        clock.UtcNow = Now + SimulatedStatusSnapshot.StaleAfter;
        Assert.Equal("online", Assert.Single(snapshot.Read()).State);

        clock.UtcNow = Now + SimulatedStatusSnapshot.StaleAfter + TimeSpan.FromSeconds(1);
        Assert.Equal("stale", Assert.Single(snapshot.Read()).State);

        AssertAccepted(snapshot.Apply(Topic(Key), Report(Key, "offline", clock.UtcNow), "VNO"));
        clock.UtcNow += TimeSpan.FromHours(1);
        Assert.Equal("offline", Assert.Single(snapshot.Read()).State);
    }

    [Fact]
    public void Bounds_known_observers_while_allowing_refresh()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));
        for (var index = 0; index < SimulatedStatusSnapshot.MaximumObservers; index++)
        {
            var key = index.ToString("x64");
            AssertAccepted(snapshot.Apply(Topic(key), Report(key, "online", Now), "VNO"));
        }

        var overflow = (SimulatedStatusSnapshot.MaximumObservers + 1).ToString("x64");
        AssertRejected(
            SimulatedStatusRejectionKind.Capacity,
            snapshot,
            Topic(overflow),
            Report(overflow, "online", Now)
        );
        Assert.Equal(SimulatedStatusSnapshot.MaximumObservers, snapshot.Read().Length);

        var refresh = 0.ToString("x64");
        AssertAccepted(
            snapshot.Apply(Topic(refresh), Report(refresh, "offline", Now.AddSeconds(1)), "VNO")
        );
    }

    [Fact]
    public async Task Listener_ignores_non_loopback_brokers_without_connecting()
    {
        var snapshot = new SimulatedStatusSnapshot(new ManualTime(Now));
        using var listener = new SimulatedStatusListener(
            Options.Create(new TrafficGeneratorOptions { Endpoint = "ws://broker.example/mqtt" }),
            snapshot,
            NullLogger<SimulatedStatusListener>.Instance
        );
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await ((IHostedService)listener).StartAsync(deadline.Token);
        await ((IHostedService)listener).StopAsync(deadline.Token);

        Assert.Empty(snapshot.Read());
    }

    private static string Topic(string publicKey, string region = "VNO") =>
        $"pulsas/simulation/{region}/{publicKey}/status";

    private static byte[] Report(string publicKey, string status, DateTimeOffset at) =>
        ObserverReports.Status(
            new ObserverIdentity(
                publicKey,
                "synthetic-observer-1",
                Model: "rak4631",
                Firmware: "1.2.3-test"
            ),
            status,
            at
        );

    private static byte[] Json(string json) => Encoding.UTF8.GetBytes(json);

    private static SimulatedStatusUpdate.Accepted AssertAccepted(SimulatedStatusUpdate update) =>
        update is SimulatedStatusUpdate.Accepted accepted
            ? accepted
            : throw new InvalidOperationException($"Expected an accepted update: {update}.");

    private static void AssertRejected(
        SimulatedStatusRejectionKind kind,
        SimulatedStatusSnapshot snapshot,
        string topic,
        byte[] payload
    )
    {
        var update = snapshot.Apply(topic, payload, "VNO");
        var rejected = update is SimulatedStatusUpdate.Rejected value
            ? value
            : throw new InvalidOperationException($"Expected a rejected update: {update}.");
        Assert.Equal(kind, rejected.Kind);
    }

    private class ManualTime(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
