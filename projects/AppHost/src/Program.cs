using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
var disposable =
    builder.ExecutionContext.IsRunMode && builder.Configuration["DisposableData"] == "true";

// Aspire generates the password once and retains it in local user secrets.
var postgres = builder.AddPostgres("postgres").WithImage("postgis/postgis").WithImageTag("18-3.6");
if (!disposable)
{
    postgres.WithDataVolume("pulsas-v1-postgres-data");
}
if (builder.ExecutionContext.IsRunMode)
{
    postgres.WithDockerfile("containers/postgres", "Containerfile");
}
var database = postgres.AddDatabase("pulsas", "pulsas_dev");
var databaseSetup = builder
    .AddDotnetProject("database-setup", "../DatabaseSetup/Pulsas.DatabaseSetup.csproj")
    .WithReference(database)
    .WaitFor(database);

var worker = builder
    .AddDotnetProject("worker", "../Worker.ApiService/Pulsas.Worker.ApiService.csproj")
    .WithReference(database)
    .WaitForCompletion(databaseSetup)
    .WithHttpHealthCheck("/health");
var gateway = builder
    .AddDotnetProject("gateway", "../Gateway.ApiService/Pulsas.Gateway.ApiService.csproj")
    .WithHttpHealthCheck("/health");
foreach (var field in new[] { "Detail", "Total" })
{
    if (builder.Configuration[$"Retention:{field}"] is { } duration)
    {
        worker.WithEnvironment($"Retention__{field}", duration);
        gateway.WithEnvironment($"Retention__{field}", duration);
    }
}
if (builder.Configuration["Paths:MinimumHopPrefixBytes"] is { } minimum)
{
    worker.WithEnvironment("Paths__MinimumHopPrefixBytes", minimum);
    gateway.WithEnvironment("Paths__MinimumHopPrefixBytes", minimum);
}
if (builder.Configuration["Deletion:BackupHandling"] is { } handling)
{
    worker.WithEnvironment("Deletion__BackupHandling", handling);
}
foreach (var role in new[] { "Repeater", "RoomServer", "Sensor", "Companion" })
{
    foreach (var field in new[] { "StaleAfter", "PendingAfter", "GracePeriod" })
    {
        if (builder.Configuration[$"NodeLifecycle:{role}:{field}"] is { } duration)
        {
            gateway.WithEnvironment($"NodeLifecycle__{role}__{field}", duration);
            worker.WithEnvironment($"NodeLifecycle__{role}__{field}", duration);
        }
    }
}
if (builder.ExecutionContext.IsRunMode)
{
    const string webHost = "127.0.0.1";
    int? webPort = disposable ? null : 5173;
    var cursorKey = builder.AddParameter(
        "gateway-cursor-key",
        new CursorKeyDefault(),
        secret: true,
        persist: !disposable
    );
    gateway
        .WithEndpoint("http", endpoint =>
        {
            endpoint.IsProxied = false;
            endpoint.TargetHost = "localhost";
            if (disposable)
            {
                endpoint.Port = null;
                endpoint.TargetPort = null;
            }
        })
        .WithReference(database)
        .WaitForCompletion(databaseSetup)
        .WithEnvironment("Gateway__EnableReceptionReads", "true")
        .WithEnvironment("Gateway__CursorSigningKey", cursorKey);

    var web = builder
        .AddExecutable("web", "npm", "../Web", "run", "dev")
        .WithHttpEndpoint(port: webPort, targetPort: webPort, env: "PORT", isProxied: false)
        .WithEndpoint("http", endpoint => endpoint.TargetHost = webHost)
        .WithHttpHealthCheck("/health")
        .WithEnvironment("PULSAS_GATEWAY_URL", gateway.GetEndpoint("http"))
        .WaitFor(gateway);
    gateway.WithEnvironment("Gateway__WebSocketFrontendOrigin", web.GetEndpoint("http"));

    var mqtt = builder
        .AddContainer("mqtt", "docker.io/library/eclipse-mosquitto", "2.0.22")
        .WithBindMount(
            "configuration/mosquitto.conf",
            "/mosquitto/config/mosquitto.conf",
            isReadOnly: true
        )
        .WithEndpoint(port: 9001, targetPort: 9001, name: "ws", scheme: "ws");
    var mqttEndpoint = ReferenceExpression.Create($"{mqtt.GetEndpoint("ws")}/mqtt");

    worker.WithEnvironment("DummyMqtt__Endpoint", mqttEndpoint).WaitFor(mqtt);
    var traffic = builder
        .AddDotnetProject("traffic-generator", "../TrafficGenerator/Pulsas.TrafficGenerator.csproj")
        .WithEnvironment("TrafficGenerator__Endpoint", mqttEndpoint)
        .WithHttpHealthCheck("/health")
        .WaitFor(worker)
        .WithHttpCommand("/traffic/start", "Start traffic", commandName: "start-traffic")
        .WithHttpCommand("/traffic/stop", "Stop traffic", commandName: "stop-traffic");
    var scenario = builder.Configuration["TrafficGenerator:Scenario"] ?? "Lithuania";
    if (builder.Environment.IsDevelopment() || scenario == "Lithuania")
    {
        // A dashboard run can switch between single-feed and regional profiles.
        var primary = builder.Configuration["DummyMqtt:Region"] ?? "VNO";
        var additional = builder
            .Configuration.GetSection("DummyMqtt:AdditionalRegions")
            .GetChildren()
            .Select(c => c.Value!)
            .ToArray();
        if (additional.Length == 0)
        {
            string[] regions = ["VNO", "KUN", "PLQ", "SQQ"];
            additional = regions.Where(code => code != primary).ToArray();
        }
        worker.WithEnvironment("DummyMqtt__Region", primary);
        traffic.WithEnvironment("TrafficGenerator__ReceivingRegions__0", primary);
        for (var i = 0; i < additional.Length; i++)
        {
            worker.WithEnvironment($"DummyMqtt__AdditionalRegions__{i}", additional[i]);
            traffic.WithEnvironment($"TrafficGenerator__ReceivingRegions__{i + 1}", additional[i]);
        }
        traffic.WithEnvironment(
            "TrafficGenerator__Region",
            builder.Configuration["TrafficGenerator:Region"] ?? primary
        );
    }
    if (builder.Environment.IsDevelopment())
    {
        var catalogue = Path.GetFullPath(
            "../../geography/catalogue.json",
            builder.AppHostDirectory
        );
        databaseSetup.WithEnvironment("GeographyCatalogue", catalogue);
        gateway.WithEnvironment("GeographyCatalogue", catalogue);
        worker
            .WithEnvironment("GeographyCatalogue", catalogue)
            .WithEnvironment("AspireFixture__LithuaniaChat", "true")
            .WithEnvironment("AspireFixture__PublicHashtag", "#test")
            .WithEnvironment("AspireFixture__PublicScope", "#lt");
        traffic.WithEnvironment("TrafficGenerator__Scenario", scenario);
        var inventory = builder.Configuration["TrafficGenerator:Inventory"];
        if (!string.IsNullOrWhiteSpace(inventory))
        {
            traffic.WithEnvironment("TrafficGenerator__Inventory", inventory);
        }
        TrafficCommands.Add(traffic, !string.IsNullOrWhiteSpace(inventory));
    }

    var studio = builder
        .AddContainer("drizzle-studio", "ghcr.io/drizzle-team/gateway", "1.7.0")
        .WithEnvironment("STORE_PATH", "/app")
        .WithEnvironment("DATABASE_URL_pulsas", database.Resource.UriExpression)
        .WithHttpEndpoint(port: 4983, targetPort: 4983)
        .WithHttpHealthCheck("/health")
        .WaitForCompletion(databaseSetup);
    if (!disposable)
    {
        studio.WithVolume("pulsas-v1-drizzle-data", "/app");
    }
}

await builder.Build().RunAsync();
