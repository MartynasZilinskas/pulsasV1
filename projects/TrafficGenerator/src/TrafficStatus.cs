namespace Pulsas.TrafficGenerator;

// OriginEvents counts transmissions before propagation. Published counts are
// completed MQTT calls, not Worker ingestion or database commits.
public record TrafficStatus(
    string State,
    Guid? RunId = null,
    long CompletedRounds = 0,
    long PublishedPacketReports = 0,
    long PublishedStatusReports = 0,
    string? Error = null,
    bool Connected = false,
    string Scenario = TrafficGeneratorOptions.DefaultScenario,
    int Seed = 42,
    long OriginEvents = 0,
    int Failures = 0,
    int Rounds = 0,
    bool Continuous = false,
    long CompletedCycles = 0,
    int IntervalMilliseconds = 0,
    double Speed = 1,
    int MaxReportsPerSecond = 0
);
