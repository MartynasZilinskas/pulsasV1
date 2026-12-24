using System.Text.Json.Serialization;
using Funcky.Monads;

namespace Pulsas.TrafficGenerator;

public interface ITrafficGeneratorManager
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    record RunScenario(
        string Scenario,
        int Rounds = 12,
        int IntervalMilliseconds = 5000,
        double Speed = 1,
        int MaxReportsPerSecond = 25,
        int Seed = 42,
        bool Continuous = false
    );

    enum RunError
    {
        AlreadyRunning,
        NothingToReplay,
        LocalBrokerRequired,
        InvalidSettings,
        InvalidInventory,
        InvalidKaunasPacing,
        MissingWorkerRegion,
        ShuttingDown,
    }

    TrafficStatus Status { get; }
    Task<TrafficStatus> StartAsync(CancellationToken cancellationToken);
    Task<Either<RunError, TrafficStatus>> RunAsync(
        RunScenario request,
        CancellationToken cancellationToken
    );
    Task<Either<RunError, TrafficStatus>> ReplayAsync(CancellationToken cancellationToken);
    Task<TrafficStatus> StopAsync(CancellationToken cancellationToken);
}
