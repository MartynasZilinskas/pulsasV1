namespace Pulsas.TrafficGenerator.Simulation;

public record ObserverConfiguration(
    string Broker,
    string Region,
    string CountryCode,
    string Model,
    string FirmwareVersion,
    string? ClientVersion = null
)
{
    // Keep the synthetic device assignment stable across replays and independent of traffic RNG.
    internal static ObserverConfiguration Sample(string broker, string region, int index) =>
        (index % 4) switch
        {
            0 => new(broker, region, "LT", "RAK4631", "v1.17.0", "meshcore-dev/meshcore-ha:3.0.7"),
            1 => new(
                broker,
                region,
                "LT",
                "Heltec V3",
                "v1.16.0",
                "meshcore-dev/meshcore-ha:3.0.6"
            ),
            2 => new(
                broker,
                region,
                "LT",
                "LILYGO T-Deck",
                "v1.17.0",
                "meshcore-dev/meshcore-ha:3.0.7"
            ),
            _ => new(
                broker,
                region,
                "LT",
                "Heltec T114",
                "v1.15.0",
                "meshcore-dev/meshcore-ha:3.0.5"
            ),
        };
}
