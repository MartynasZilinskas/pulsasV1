namespace Pulsas.TrafficGenerator;

public record TrafficGeneratorOptions
{
    internal const string DefaultScenario = "Lithuania";
    public string Scenario { get; init; } = DefaultScenario;
    public int Seed { get; init; } = 42;
    public bool SimulatedStatus { get; init; }
    public DateTimeOffset? StartAt { get; init; }
    public double Speed { get; init; } = 1;
    public string? Inventory { get; init; }
    public string Endpoint { get; init; } = "ws://localhost:9001/mqtt";
    public string Region { get; init; } = "VNO";
    public int ObserverCount { get; init; } = 3;
    public int Rounds { get; init; } = 12;
    public int IntervalMilliseconds { get; init; } = 5_000;
    public int Qos { get; init; } = 1;
    public int DurationSeconds { get; init; } = 120;
    public int MaxReportsPerSecond { get; init; } = 25;
    public string[] ReceivingRegions { get; init; } = [];
    internal bool Interactive { get; init; }
    internal bool Continuous { get; init; }
    internal bool Bounded => Interactive || Scenario is "Busy" or "Faults" or "Lithuania";

    // Keep synthetic network presence off external Worker feeds.
    internal bool LocalBroker =>
        Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
        && uri.Host is "127.0.0.1" or "[::1]" or "localhost";

    public bool IsValid() =>
        Scenario
            is "Kaunas"
                or "Repeater"
                or "Outages"
                or "Conversations"
                or "Custom"
                or "KaunasV2"
                or "Peers"
                or "Probes"
                or "Sensors"
                or "Regional"
                or "Lithuania"
                or "Partition"
                or "LongLink"
                or "Busy"
                or "Faults"
        && (Scenario != "Custom" || !string.IsNullOrWhiteSpace(Inventory))
        && double.IsFinite(Speed)
        && Speed is >= 0.01 and <= 1000
        && (!Interactive || IntervalMilliseconds <= 3_600_000)
        && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme is "ws" or "wss"
        && (!SimulatedStatus || uri.IsLoopback)
        && (
            !Bounded
            || (
                LocalBroker
                && DurationSeconds is >= 1 and <= 3600
                && MaxReportsPerSecond is >= 1 and <= 100
                && Rounds <= 1000
                && IntervalMilliseconds >= 1000
            )
        )
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment)
        && !string.IsNullOrEmpty(Region)
        && !Region.Any(c => c is '/' or '+' or '#' or '\0')
        && ObserverCount > 0
        && Rounds > 0
        && IntervalMilliseconds >= (Scenario == "Kaunas" ? 0 : 1)
        && (Scenario is not ("Faults" or "Outages") || IntervalMilliseconds <= int.MaxValue - 500)
        && Qos is >= 0 and <= 2;
}
