using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.Configuration;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Ingestion;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.Persistence;
using Pulsas.ServiceDefaults;
using Pulsas.Worker.ApiService;
using Pulsas.Worker.ApiService.Chat;
using Pulsas.Worker.ApiService.Configuration;
using Pulsas.Worker.ApiService.Delivery;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddSecretJsonFiles(Environment.GetEnvironmentVariable("PULSAS_SECRETS_PATH"));
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);
builder.Services.AddSingleton(
    PacketConfiguration.Read(
        builder.Configuration,
        isDevelopment: builder.Environment.IsDevelopment()
    )
);
builder.AddServiceDefaults();

var deliveryEnabled =
    builder.Environment.IsDevelopment()
    || builder.Configuration.GetValue<bool>("ReportDelivery:Enabled");
if (deliveryEnabled)
{
    var connectionString = builder.Configuration.GetConnectionString("pulsas")
        ?? throw new InvalidOperationException("ConnectionStrings:pulsas is required.");
    builder.Services.AddDbContextFactory<TrackingDbContext>(options =>
        TrackingDatabase.Configure(options, connectionString)
    );
    builder.Services.AddSingleton<IClock>(SystemClock.Instance);
    builder.Services.AddSingleton(
        new HistoryRetention(
            builder.Configuration[HistoryRetention.DetailKey],
            builder.Configuration[HistoryRetention.TotalKey]
        )
    );
    builder.Services.AddSingleton<ITrafficCompactionManager, TrafficCompactionManager>();
    builder.Services.AddSingleton<IObserverReportManager, ObserverReportManager>();
    builder.Services.AddSingleton<IObserverReceptionManager, ObserverReceptionManager>();
    builder.Services.AddSingleton<IRepeaterActivityManager, RepeaterActivityManager>();
    builder.Services.AddSingleton<IForwardingDeclineManager, ForwardingDeclineManager>();
    builder.Services.AddSingleton<ILinkDeclineManager, LinkDeclineManager>();
    builder.Services.AddSingleton<IDistantLinkManager, DistantLinkManager>();
    builder.Services.AddSingleton<INightGapManager, NightGapManager>();
    builder.Services.AddSingleton<IPropagationManager, PropagationManager>();
    builder.Services.AddSingleton<IRoutingLoopManager, RoutingLoopManager>();
    builder.Services.AddSingleton<IResolutionDeclineManager, ResolutionDeclineManager>();
    builder.Services.AddSingleton<IRouteChangeManager, RouteChangeManager>();
    builder.Services.AddSingleton<ITelemetryCompactionManager, TelemetryCompactionManager>();
    builder.Services.AddSingleton<IPacketRetentionManager, PacketRetentionManager>();
    builder.Services.AddSingleton(
        NodeLifecycleConfiguration.Read(key => builder.Configuration[key])
    );
    builder.Services.AddSingleton(
        new BackupHandling(builder.Configuration["Deletion:BackupHandling"])
    );
    builder.Services.AddSingleton<IIdentityDeletionManager, IdentityDeletionManager>();
    builder.Services.AddScoped<IAdvertNodeManager, AdvertNodeManager>();
    builder.Services.AddSingleton(
        HopPrefixPolicy.Read(builder.Configuration[HopPrefixPolicy.ConfigurationKey])
    );
    builder.Services.AddScoped<IPathAssessmentManager, PathAssessmentManager>();
    builder.Services.AddSingleton<IReportReceiver, ReportReceiver>();
    builder.Services.AddScoped<IReportIngestionManager, ReportIngestionManager>();
    builder.Services.AddScoped<IObserverStatusManager, ObserverStatusManager>();
    builder.Services.AddSingleton<ITransportScopeMatcher, TransportScopeMatcher>();
    builder.Services.AddScoped<IReportQueueProcessor, ReportQueueProcessor>();
    builder.Services.AddScoped<IPacketPayloadManager, PacketPayloadManager>();
    builder.Services.AddScoped<IGroupTextManager>(services => new GroupTextManager(
        services.GetRequiredService<TrackingDbContext>(),
        services.GetRequiredService<PacketConfiguration>().Channels,
        services.GetRequiredService<IClock>(),
        services.GetRequiredService<PacketConfiguration>().ExplicitKeyRevision
    ));
    builder.Services.AddScoped<IChannelCatalogueManager>(services => new ChannelCatalogueManager(
        services.GetRequiredService<TrackingDbContext>(),
        services.GetRequiredService<PacketConfiguration>().Channels,
        services.GetRequiredService<IClock>()
    ));
    builder
        .Services.AddOptions<ReportDeliveryOptions>()
        .Configure<IConfiguration>(
            (options, configuration) =>
            {
                var delivery = configuration.GetSection("ReportDelivery");
                options.MaximumAttempts = delivery.GetValue(
                    nameof(options.MaximumAttempts),
                    options.MaximumAttempts
                );
                options.RetryDelaySeconds = delivery.GetValue(
                    nameof(options.RetryDelaySeconds),
                    options.RetryDelaySeconds
                );
                options.PollDelayMilliseconds = delivery.GetValue(
                    nameof(options.PollDelayMilliseconds),
                    options.PollDelayMilliseconds
                );
                options.ContentConcurrency = delivery.GetValue(
                    nameof(options.ContentConcurrency),
                    options.ContentConcurrency
                );
                options.ArchiveRetentionCount = delivery.GetValue(
                    nameof(options.ArchiveRetentionCount),
                    options.ArchiveRetentionCount
                );
                options.QuarantineRetentionCount = delivery.GetValue(
                    nameof(options.QuarantineRetentionCount),
                    options.QuarantineRetentionCount
                );
            }
        )
        .Validate(
            options => options.IsValid(),
            "ReportDelivery requires distinct valid queue names, positive attempt/poll/concurrency/retention limits and a nonnegative retry delay."
        )
        .ValidateOnStart();
    builder.Services.AddHostedService<ChannelCatalogueInitializer>();
    builder.Services.AddHostedService<ReportQueueConsumer>();
    builder.Services.AddHostedService<HourlyCompaction>();
    builder
        .Services.AddOptions<DummyMqttOptions>()
        .BindConfiguration("DummyMqtt")
        .Validate(
            options => options.IsValid(),
            "DummyMqtt requires a WebSocket endpoint and a region safe for one MQTT topic segment."
        )
        .ValidateOnStart();
    builder.Services.AddSingleton<DummyMqttConsumer>();
    builder.Services.AddHostedService(provider => provider.GetRequiredService<DummyMqttConsumer>());
    builder
        .Services.AddHealthChecks()
        .AddCheck<DummyMqttConsumer>("dummy-mqtt", tags: ["ready"])
        .AddCheck<ReportQueueReadiness>("report-queues", tags: ["ready"]);
}

var app = builder.Build();
app.MapDefaultEndpoints();
if (deliveryEnabled)
{
    app.MapHealthChecks(
        "/ready",
        new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }
    );
    if (!app.Environment.IsDevelopment())
    {
        app.MapHealthChecks(
            "/alive",
            new HealthCheckOptions { Predicate = check => check.Tags.Contains("live") }
        );
    }
}
await app.RunAsync();
