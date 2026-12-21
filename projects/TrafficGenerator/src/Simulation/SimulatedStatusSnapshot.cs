using System.Collections.Immutable;
using Funcky.Monads;

namespace Pulsas.TrafficGenerator.Simulation;

// Bounded development-only snapshot of synthetic observer status. It never feeds
// live observer presence or the packet reception queue.
public class SimulatedStatusSnapshot(TimeProvider time)
{
    public const int MaximumObservers = 256;
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    private readonly object gate = new();
    private readonly Dictionary<string, SimulatedStatusReport> reports = new(
        StringComparer.Ordinal
    );

    public ImmutableArray<SimulatedObserverStatus> Read()
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            return
            [
                .. reports
                    .Values.OrderBy(report => report.PublicKey, StringComparer.Ordinal)
                    .Select(report => new SimulatedObserverStatus(
                        report.PublicKey,
                        report.Name,
                        report.Model,
                        report.FirmwareVersion,
                        report.Region,
                        report.Timestamp,
                        State(report, now)
                    )),
            ];
        }
    }

    public SimulatedStatusUpdate Apply(string topic, byte[] payload, string region) =>
        SimulatedStatusReportParser
            .Parse(topic, payload, region, time.GetUtcNow())
            .Match<SimulatedStatusUpdate>(
                left: rejected => new SimulatedStatusUpdate.Rejected(
                    rejected.Kind,
                    rejected.Detail
                ),
                right: Store
            );

    private SimulatedStatusUpdate Store(SimulatedStatusReport report)
    {
        lock (gate)
        {
            if (reports.TryGetValue(report.PublicKey, out var existing))
            {
                if (report.Timestamp < existing.Timestamp)
                {
                    return new SimulatedStatusUpdate.Rejected(
                        SimulatedStatusRejectionKind.Older,
                        "timestamp"
                    );
                }

                if (report.Timestamp == existing.Timestamp)
                {
                    return new SimulatedStatusUpdate.Rejected(
                        SimulatedStatusRejectionKind.Duplicate,
                        "timestamp"
                    );
                }
            }
            else if (reports.Count >= MaximumObservers)
            {
                return new SimulatedStatusUpdate.Rejected(
                    SimulatedStatusRejectionKind.Capacity,
                    "observers"
                );
            }

            reports[report.PublicKey] = report;
            return new SimulatedStatusUpdate.Accepted(
                new SimulatedObserverStatus(
                    report.PublicKey,
                    report.Name,
                    report.Model,
                    report.FirmwareVersion,
                    report.Region,
                    report.Timestamp,
                    report.Online ? "online" : "offline"
                )
            );
        }
    }

    // Disconnection is a durable state; only an unrefreshed online report goes stale.
    private static string State(SimulatedStatusReport report, DateTimeOffset now) =>
        report.Online
            ? now - report.Timestamp > StaleAfter
                ? "stale"
                : "online"
            : "offline";
}
