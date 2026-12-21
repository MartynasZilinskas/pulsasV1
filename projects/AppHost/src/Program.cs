using Microsoft.Extensions.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// Aspire generates the password once and retains it in local user secrets.
var postgres = builder
    .AddPostgres("postgres")
    .WithImage("postgis/postgis")
    .WithImageTag("18-3.6")
    .WithDataVolume("pulsas-v1-postgres-data");
if (builder.ExecutionContext.IsRunMode)
{
    postgres.WithDockerfile("containers/postgres", "Containerfile");
}
var database = postgres.AddDatabase("pulsas", "pulsas_dev");
var databaseSetup = builder
    .AddProject<Projects.Pulsas_DatabaseSetup>("database-setup")
    .WithReference(database)
    .WaitFor(database);

var worker = builder
    .AddProject<Projects.Pulsas_Worker_ApiService>("worker")
    .WithReference(database)
    .WaitForCompletion(databaseSetup)
    .WithHttpHealthCheck("/health");
var gateway = builder
    .AddProject<Projects.Pulsas_Gateway_ApiService>("gateway")
    .WithHttpHealthCheck("/health");
if (builder.ExecutionContext.IsRunMode)
{
    const string webHost = "127.0.0.1";
    const int webPort = 5173;
    var webOrigin = $"http://{webHost}:{webPort}";
    var cursorKey = builder.AddParameter(
        "gateway-cursor-key",
        new CursorKeyDefault(),
        secret: true,
        persist: true
    );
    gateway
        .WithEndpoint("http", endpoint =>
        {
            endpoint.IsProxied = false;
            endpoint.TargetHost = "localhost";
        })
        .WithReference(database)
        .WaitForCompletion(databaseSetup)
        .WithEnvironment("Gateway__EnableReceptionReads", "true")
        .WithEnvironment("Gateway__CursorSigningKey", cursorKey)
        .WithEnvironment("Gateway__WebSocketFrontendOrigin", webOrigin);

    builder
        .AddExecutable("web", "npm", "../Web", "run", "dev")
        .WithHttpEndpoint(port: webPort, targetPort: webPort, env: "PORT", isProxied: false)
        .WithEndpoint("http", endpoint => endpoint.TargetHost = webHost)
        .WithHttpHealthCheck("/health")
        .WithEnvironment("PULSAS_GATEWAY_URL", gateway.GetEndpoint("http"))
        .WaitFor(gateway);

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
    if (builder.Configuration["TrafficGenerator:Scenario"] is null or "Lithuania")
    {
        string[] regions = ["VNO", "KUN", "PLQ", "SQQ"];
        if (builder.Environment.IsDevelopment())
        {
            databaseSetup.WithEnvironment("DOTNET_ENVIRONMENT", Environments.Development);
            for (var i = 0; i < regions.Length; i++)
            {
                databaseSetup.WithEnvironment($"AspireFixture__LithuaniaRegions__{i}", regions[i]);
            }
        }
        var primary = builder.Configuration["DummyMqtt:Region"] ?? "VNO";
        if (!builder.Configuration.GetSection("DummyMqtt:AdditionalRegions").GetChildren().Any())
        {
            worker.WithEnvironment("DummyMqtt__Region", primary);
            var index = 0;
            foreach (var region in regions.Where(code => code != primary))
            {
                worker.WithEnvironment($"DummyMqtt__AdditionalRegions__{index++}", region);
            }
        }
    }
    if (builder.Environment.IsDevelopment())
    {
        worker
            .WithEnvironment("AspireFixture__PublicHashtag", "#test")
            .WithEnvironment("AspireFixture__PublicScope", "#lt");
    }

    builder
        .AddProject<Projects.Pulsas_TrafficGenerator>("traffic-generator")
        .WithEnvironment("TrafficGenerator__Endpoint", mqttEndpoint)
        .WithHttpHealthCheck("/health")
        .WaitFor(worker)
        .WithHttpCommand("/traffic/start", "Start traffic", commandName: "start-traffic")
        .WithHttpCommand("/traffic/stop", "Stop traffic", commandName: "stop-traffic");

    builder
        .AddContainer("drizzle-studio", "ghcr.io/drizzle-team/gateway", "1.7.0")
        .WithVolume("pulsas-v1-drizzle-data", "/app")
        .WithEnvironment("STORE_PATH", "/app")
        .WithEnvironment("DATABASE_URL_pulsas", database.Resource.UriExpression)
        .WithHttpEndpoint(port: 4983, targetPort: 4983)
        .WithHttpHealthCheck("/health")
        .WaitForCompletion(databaseSetup);
}

await builder.Build().RunAsync();
