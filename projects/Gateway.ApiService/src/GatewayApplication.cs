using System.Net;
using System.Security.Cryptography;
using ChilliCream.Nitro.App;
using HotChocolate.AspNetCore;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using NodaTime;
using Npgsql;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Chat;
using Pulsas.PacketProcessing.Core.Geography;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.PacketProcessing.Core.Telemetry;
using Pulsas.PacketProcessing.GraphQL;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.ServiceDefaults;

namespace Pulsas.Gateway.ApiService;

public static class GatewayApplication
{
    private const int MaximumRequestBytes = 16 * 1024;
    private const string SocketPath = "/graphql/ws";

    public static WebApplication Build(
        WebApplicationOptions options,
        Action<WebApplicationBuilder>? configure = null
    )
    {
        var builder = WebApplication.CreateBuilder(options);
        configure?.Invoke(builder);
        builder.AddServiceDefaults();
        var readsEnabled =
            builder.Environment.IsDevelopment()
            && builder.Configuration.GetValue<bool>("Gateway:EnableReceptionReads");
        var frontendOrigin = readsEnabled
            ? ReadWebSocketFrontendOrigin(builder.Configuration)
            : null;
        if (readsEnabled)
        {
            builder.Services.AddSingleton(MapConfiguration.Read(builder.Configuration));
            builder.Services.AddSingleton(
                new HistoryRetention(
                    builder.Configuration[HistoryRetention.DetailKey],
                    builder.Configuration[HistoryRetention.TotalKey]
                )
            );
            builder.Services.AddSingleton<PacketHistory>();
            builder.Services.AddSingleton(AdvertPrefixPolicy.Read(builder.Configuration));
            builder.Services.AddSingleton(
                NodeLifecycleConfiguration.Read(key => builder.Configuration[key])
            );
            builder.Services.AddSingleton(
                HopPrefixPolicy.Read(builder.Configuration[HopPrefixPolicy.ConfigurationKey])
            );
            builder.WebHost.ConfigureKestrel(options =>
                options.Limits.MaxRequestBodySize = MaximumRequestBytes
            );
            var connection = new NpgsqlConnectionStringBuilder(
                builder.Configuration.GetConnectionString("pulsas")
                    ?? throw new InvalidOperationException(
                        "ConnectionStrings:pulsas is required for reception reads."
                    )
            )
            {
                CommandTimeout = 2,
                IncludeErrorDetail = false,
                MaxPoolSize = 4,
            };
            builder.Services.AddDbContextFactory<TrackingDbContext>(options =>
                TrackingDatabase.Configure(options, connection.ConnectionString)
            );
            builder.Services.AddSingleton<ReceptionReadManager>();
            builder.Services.TryAddSingleton<IReceptionReadManager>(services =>
                services.GetRequiredService<ReceptionReadManager>()
            );
            builder.Services.TryAddSingleton<IReceptionBrowserManager>(services =>
                services.GetRequiredService<ReceptionReadManager>()
            );
            builder.Services.TryAddSingleton<IReceptionLiveReadManager>(services =>
                services.GetRequiredService<ReceptionReadManager>()
            );
            builder.Services.TryAddSingleton<INodeRegistryReadManager, NodeRegistryReadManager>();
            builder.Services.TryAddSingleton<INodeActivityManager, NodeActivityManager>();
            builder.Services.TryAddSingleton<INodeTelemetryManager, NodeTelemetryManager>();
            builder.Services.TryAddSingleton<IResolvedHopManager, ResolvedHopManager>();
            builder.Services.TryAddSingleton<IRepeaterTrafficManager, RepeaterTrafficManager>();
            builder.Services.AddSingleton<PathEvidenceManager>();
            builder.Services.TryAddSingleton<IPathEvidenceManager>(s =>
                s.GetRequiredService<PathEvidenceManager>()
            );
            builder.Services.AddSingleton<BridgeRefresh>();
            builder.Services.TryAddSingleton<IBridgeManager>(s =>
                s.GetRequiredService<BridgeRefresh>()
            );
            builder.Services.AddHostedService(s => s.GetRequiredService<BridgeRefresh>());
            builder.Services.AddSingleton(services => new PostgresSubscriptionListener(
                new NpgsqlConnectionStringBuilder(connection.ConnectionString)
                {
                    Pooling = false,
                    Enlist = false,
                    KeepAlive = 15,
                    Timeout = 2,
                    ApplicationName = "pulsas-v1-live-listener",
                }.ConnectionString,
                services.GetRequiredService<ILogger<PostgresSubscriptionListener>>()
            ));
            builder.Services.TryAddSingleton<ILiveSubscriptionSource>(services =>
                services.GetRequiredService<PostgresSubscriptionListener>()
            );
            builder.Services.AddHostedService(services =>
                services.GetRequiredService<PostgresSubscriptionListener>()
            );
            builder.Services.TryAddSingleton<IClock>(SystemClock.Instance);
            builder.Services.TryAddSingleton<IMeshTrafficReadManager, MeshTrafficReadManager>();
            builder.Services.TryAddSingleton<
                IObserverReportReadManager,
                ObserverReportReadManager
            >();
            builder.Services.TryAddSingleton<
                IMeshPacketGroupReadManager,
                MeshPacketGroupReadManager
            >();
            builder.Services.TryAddSingleton<
                IMeshPacketPayloadReadManager,
                MeshPacketPayloadReadManager
            >();
            var cursorKey = new byte[32];
            if (
                builder.Configuration["Gateway:CursorSigningKey"] is not { } encodedKey
                || !Convert.TryFromBase64String(encodedKey, cursorKey, out var length)
                || length != cursorKey.Length
            )
            {
                throw new InvalidOperationException(
                    "Gateway:CursorSigningKey must contain 32 bytes encoded as Base64."
                );
            }
            builder.Services.AddSingleton(new ReceptionBrowserCursor(cursorKey));
            builder.Services.TryAddSingleton<IMeshChannelReadManager, MeshChannelReadManager>();
            builder
                .Services.AddGraphQLServer()
                .AddReceptionBrowser()
                .AddTypeExtension<MapConfigurationQuery>()
                .AddTypeExtension<AdvertPrefixPolicyQuery>()
                .AddSubscriptionType<LiveSubscription>()
                .AddHttpRequestInterceptor<QueryOnlyHttpInterceptor>()
                .AddSocketSessionInterceptor<LiveSocketInterceptor>()
                .ConfigureValidation(
                    (_, validator) =>
                        validator.AddRule((_, _) => new RootReadLimitRule(), (_, _) => true)
                )
                .BindRuntimeType<Instant, InstantType>()
                .ModifyRequestOptions(options =>
                {
                    options.ExecutionTimeout = TimeSpan.FromSeconds(3);
                    options.IncludeExceptionDetails = false;
                })
                .ModifyCostOptions(options =>
                {
                    options.EnforceCostLimits = true;
                    options.MaxFieldCost = 36_000;
                    options.MaxTypeCost = 12_000;
                });
        }

        var app = builder.Build();
        app.MapDefaultEndpoints();
        if (builder.Configuration["GeographyCatalogue"] is { } path)
        {
            var bytes = BoundaryCatalogue.Load(path).GeoJson;
            var tag = new EntityTagHeaderValue(
                $"\"{Convert.ToHexString(SHA256.HashData(bytes.Span))}\""
            );
            app.MapGet("/geography/areas.geojson", (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "public, no-cache";
                return Results.Bytes(bytes, "application/geo+json", entityTag: tag);
            });
        }
        if (readsEnabled)
        {
            var socketSlots = new SemaphoreSlim(16, 16);
            app.UseWebSockets();
            app.Use(
                async (context, next) =>
                {
                    if (context.Request.Path.StartsWithSegments("/graphql"))
                    {
                        if (
                            context.Connection.RemoteIpAddress is not { } remote
                            || !IPAddress.IsLoopback(remote)
                            || !IsLoopbackHost(context.Request.Host.Host)
                        )
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                        }
                        if (
                            !HasLocalOrigin(
                                context.Request,
                                context.Request.Path == SocketPath
                                && context.WebSockets.IsWebSocketRequest
                                    ? frontendOrigin
                                    : null
                            )
                        )
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return;
                        }

                        if (context.Request.Path == SocketPath)
                        {
                            if (
                                !HttpMethods.IsGet(context.Request.Method)
                                || context.Request.QueryString.HasValue
                                || !context.WebSockets.IsWebSocketRequest
                                || !context.WebSockets.WebSocketRequestedProtocols.Contains(
                                    "graphql-transport-ws",
                                    StringComparer.Ordinal
                                )
                                || context.WebSockets.WebSocketRequestedProtocols.Contains(
                                    "graphql-ws",
                                    StringComparer.Ordinal
                                )
                            )
                            {
                                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                                return;
                            }
                            if (!socketSlots.Wait(0))
                            {
                                context.Response.StatusCode =
                                    StatusCodes.Status503ServiceUnavailable;
                                return;
                            }
                            try
                            {
                                var feature = context.Features.Get<IHttpWebSocketFeature>()!;
                                var bounded = new BoundedWebSocketFeature(feature);
                                context.Features.Set<IHttpWebSocketFeature>(bounded);
                                context.Features.Set(bounded);
                                await next(context);
                            }
                            finally
                            {
                                socketSlots.Release();
                            }
                            return;
                        }

                        if (!context.Request.Path.StartsWithSegments("/graphql/ui"))
                        {
                            if (
                                !HttpMethods.IsPost(context.Request.Method)
                                || context.Request.QueryString.HasValue
                            )
                            {
                                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                                return;
                            }
                            if (!context.Request.HasJsonContentType())
                            {
                                context.Response.StatusCode =
                                    StatusCodes.Status415UnsupportedMediaType;
                                return;
                            }
                            if (context.Request.ContentLength > MaximumRequestBytes)
                            {
                                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                                return;
                            }
                        }
                    }
                    await next(context);
                }
            );
            app.MapGraphQLWebSocket(SocketPath)
                .WithOptions(options =>
                {
                    options.ConnectionInitializationTimeout = TimeSpan.FromSeconds(3);
                    options.MaxAllowedMessageSize = MaximumRequestBytes;
                });
            app.MapGraphQLHttp("/graphql")
                .WithOptions(options =>
                {
                    options.EnableGetRequests = false;
                    options.EnableMultipartRequests = false;
                    options.Batching = AllowedBatching.None;
                });
            app.MapNitroApp("/graphql/ui")
                .WithOptions(options =>
                {
                    options.GraphQLEndpoint = "/graphql";
                    options.UseGet = false;
                    options.DisableTelemetry = true;
                    options.ServeMode = ServeMode.Embedded;
                });
        }

        app.Logger.LogInformation(
            "Gateway started; development reception reads: {Enabled}.",
            readsEnabled
        );
        return app;
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || host is "127.0.0.1" or "[::1]";

    private static string? ReadWebSocketFrontendOrigin(IConfiguration configuration)
    {
        const string key = "Gateway:WebSocketFrontendOrigin";
        var value = configuration[key];
        if (
            value is not null
            && (
                !Uri.TryCreate(value, UriKind.Absolute, out var origin)
                || origin.Scheme != Uri.UriSchemeHttp
                || !IsLoopbackHost(origin.Host)
                || value.Contains('@')
                || value != origin.GetLeftPart(UriPartial.Authority)
            )
        )
        {
            throw new InvalidOperationException($"{key} must be an HTTP loopback origin.");
        }
        return value;
    }

    private static bool HasLocalOrigin(HttpRequest request, string? frontendOrigin) =>
        !request.Headers.TryGetValue(HeaderNames.Origin, out var origins)
        || (
            origins.Count == 1
            && (
                (frontendOrigin is not null && origins[0] == frontendOrigin)
                || string.Equals(
                    origins[0],
                    $"{request.Scheme}://{request.Host.Value}",
                    StringComparison.OrdinalIgnoreCase
                )
            )
        );
}
