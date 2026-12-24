using Funcky.Monads;
using Pulsas.ServiceDefaults;
using Pulsas.TrafficGenerator;
using Pulsas.TrafficGenerator.Simulation;
using static Pulsas.TrafficGenerator.ITrafficGeneratorManager;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder
    .Services.AddOptions<TrafficGeneratorOptions>()
    .Bind(builder.Configuration.GetSection("TrafficGenerator"))
    .Validate(options => options.IsValid(), "Invalid TrafficGenerator configuration.")
    .ValidateOnStart();
builder.Services.AddSingleton<TrafficGeneratorManager>();
builder.Services.AddSingleton<ITrafficGeneratorManager>(services =>
    services.GetRequiredService<TrafficGeneratorManager>()
);
builder.Services.AddHostedService(services =>
    services.GetRequiredService<TrafficGeneratorManager>()
);
var simulatedStatus =
    builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("TrafficGenerator:SimulatedStatus");
if (simulatedStatus)
{
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<SimulatedStatusSnapshot>();
    builder.Services.AddHostedService<SimulatedStatusListener>();
}

var app = builder.Build();
app.MapDefaultEndpoints();
if (app.Environment.IsDevelopment())
{
    app.MapGet("/traffic/status", (ITrafficGeneratorManager manager) => manager.Status);
    app.MapPost(
        "/traffic/run",
        async (
            RunScenario request,
            ITrafficGeneratorManager manager,
            CancellationToken cancellationToken
        ) => RunResult(await manager.RunAsync(request, cancellationToken))
    );
    app.MapPost(
        "/traffic/replay",
        async (ITrafficGeneratorManager manager, CancellationToken cancellationToken) =>
            RunResult(await manager.ReplayAsync(cancellationToken))
    );
    app.MapPost(
        "/traffic/start",
        async (ITrafficGeneratorManager manager, CancellationToken cancellationToken) =>
            Results.Ok(await manager.StartAsync(cancellationToken))
    );
    app.MapPost(
        "/traffic/stop",
        async (ITrafficGeneratorManager manager, CancellationToken cancellationToken) =>
            Results.Ok(await manager.StopAsync(cancellationToken))
    );
}

if (simulatedStatus)
{
    app.MapGet("/traffic/observers", (SimulatedStatusSnapshot snapshot) => snapshot.Read());
}

await app.RunAsync();

static IResult RunResult(Either<RunError, TrafficStatus> result) =>
    result.Match<IResult>(
        left: error =>
            Results.Problem(
                statusCode: error
                    is RunError.AlreadyRunning
                        or RunError.NothingToReplay
                        or RunError.ShuttingDown
                    ? StatusCodes.Status409Conflict
                    : StatusCodes.Status400BadRequest,
                detail: error switch
                {
                    RunError.AlreadyRunning =>
                        "Stop the current run before starting another scenario.",
                    RunError.NothingToReplay => "Start a run before replaying it.",
                    RunError.LocalBrokerRequired => "Scenario controls require a loopback broker.",
                    RunError.InvalidInventory =>
                        "Check the configured custom inventory and its round numbers.",
                    RunError.InvalidKaunasPacing =>
                        "Kaunas requires speed 1 and enough time for five chat turns. Try 12 rounds at 5000 ms.",
                    RunError.MissingWorkerRegion =>
                        "The Worker subscriptions do not cover the selected scenario.",
                    RunError.ShuttingDown => "The traffic generator is shutting down.",
                    _ =>
                        "Check the scenario, rounds (1–1000), interval (1000–3600000 ms), speed (0.01–1000) and reports per second (1–100). Custom requires a configured inventory.",
                }
            ),
        right: status => Results.Ok(status)
    );
