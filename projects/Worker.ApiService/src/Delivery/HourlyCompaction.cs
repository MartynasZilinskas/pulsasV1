using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.ApiService.Delivery;

public class HourlyCompaction(
    IClock clock,
    ITrafficCompactionManager traffic,
    IPacketRetentionManager packets,
    IIdentityDeletionManager identities,
    ITelemetryCompactionManager telemetry,
    IObserverReportManager reports,
    IObserverReceptionManager receptions,
    IRepeaterActivityManager repeaters,
    IForwardingDeclineManager forwarding,
    ILinkDeclineManager links,
    IDistantLinkManager distantLinks,
    INightGapManager nights,
    IPropagationManager propagation,
    IRoutingLoopManager loops,
    IResolutionDeclineManager resolution,
    IRouteChangeManager routes,
    DummyMqttConsumer mqtt,
    ILogger<HourlyCompaction> logger
) : BackgroundService
{
    // Tests substitute the timer provider; production uses system time.
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(CheckReportsAsync(stoppingToken), MaintainHistoryAsync(stoppingToken));

    private async Task CheckReportsAsync(CancellationToken cancellationToken)
    {
        // Check at the existing presence interval, independently of long hourly backfills.
        using var timer = new PeriodicTimer(ObserverRow.Freshness.ToTimeSpan(), Time);
        do
        {
            try
            {
                var failedSince = mqtt.SubscriptionFailedSince;
                await reports.CheckAsync(
                    new(
                        clock.GetCurrentInstant(),
                        failedSince.HasValue,
                        [.. mqtt.ReceivingRegions],
                        failedSince
                    ),
                    cancellationToken
                );
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Observer report check failed: {ErrorType}. Retrying next minute.",
                    error.GetType().Name
                );
            }
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private async Task MaintainHistoryAsync(CancellationToken stoppingToken)
    {
        LocalDate? lastCleanup = null;
        LocalDate? lastTelemetryCleanup = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetCurrentInstant();
            var today = now.InUtc().Date;
            try
            {
                if (
                    await CompactTelemetryAsync(
                        new(now, today != lastTelemetryCleanup),
                        stoppingToken
                    )
                )
                {
                    lastTelemetryCleanup = today;
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Telemetry maintenance failed: {ErrorType}. Retrying next hour.",
                    error.GetType().Name
                );
            }
            try
            {
                await CompactTrafficAsync(now, stoppingToken);
                var asOf = clock.GetCurrentInstant();
                await CheckAsync("Observer reception", receptions.CheckAsync, asOf, stoppingToken);
                await CheckAsync("Repeater activity", repeaters.CheckAsync, asOf, stoppingToken);
                await CheckAsync("Forwarding decline", forwarding.CheckAsync, asOf, stoppingToken);
                var linksReady = await CheckAsync(
                    "Link decline",
                    links.CheckAsync,
                    asOf,
                    stoppingToken
                );
                if (await CheckAsync("Distant links", distantLinks.CheckAsync, asOf, stoppingToken))
                {
                    if (
                        await CheckAsync("Propagation", propagation.CheckAsync, asOf, stoppingToken)
                        && linksReady
                    )
                    {
                        await CheckAsync("Observed routes", routes.CheckAsync, asOf, stoppingToken);
                    }
                }
                await CheckAsync("Nighttime gaps", nights.CheckAsync, asOf, stoppingToken);
                await CheckAsync("Routing loops", CheckLoopsAsync, asOf, stoppingToken);
                await CheckAsync("Path resolution", resolution.CheckAsync, asOf, stoppingToken);
                if (today != lastCleanup)
                {
                    var result = await packets.CleanAsync(new(now), stoppingToken);
                    logger.LogInformation(
                        "Expired {Removed} packet receptions.",
                        result.ReceptionsRemoved
                    );
                    if (result.Backlog > 0)
                    {
                        logger.LogWarning(
                            "{Backlog} expired packet receptions await aggregation or retained dependencies. Retrying daily.",
                            result.Backlog
                        );
                    }
                    var expiry = await identities.ExpireAsync(now, stoppingToken);
                    logger.LogInformation(
                        "Expired {Count} non-observer identities.",
                        expiry.Removed
                    );
                    if (expiry.Deferred > 0)
                    {
                        logger.LogWarning(
                            "Deferred {Count} expirations. Check recovery, delivery, shared dependencies and Deletion:BackupHandling with an identity preview.",
                            expiry.Deferred
                        );
                    }
                    lastCleanup = today;
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Traffic compaction or packet cleanup failed: {ErrorType}. Retrying next hour.",
                    error.GetType().Name
                );
            }
            var next = HistoryRetention.Hour(now) + Duration.FromHours(1);
            var delay = next - clock.GetCurrentInstant();
            if (delay > Duration.Zero)
            {
                await Task.Delay(delay.ToTimeSpan(), stoppingToken);
            }
        }
    }

    private async Task<bool> CompactTelemetryAsync(
        ITelemetryCompactionManager.Run run,
        CancellationToken cancellationToken
    )
    {
        var targets = await telemetry.PendingAsync(run, cancellationToken);
        var complete = true;
        long pending = 0,
            pruned = 0,
            expired = 0;
        foreach (var node in targets)
        {
            try
            {
                var result = await telemetry.MaintainAsync(new(node, run), cancellationToken);
                pending += result.Pending;
                pruned += result.Pruned;
                expired += result.Expired;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                complete = false;
                logger.LogError(
                    "Telemetry compaction or cleanup failed for {Node}: {ErrorType}. Retrying next hour.",
                    node,
                    error.GetType().Name
                );
            }
        }
        logger.LogInformation(
            "Checked {Targets} telemetry targets; expired {Samples} readings and {Hours} summaries.",
            targets.Length,
            pruned,
            expired
        );
        if (pending > 0)
        {
            logger.LogWarning(
                "{Count} undated or post-pruning readings cannot be reconciled with hourly history. Retaining them outside statistics.",
                pending
            );
        }
        return complete;
    }

    private async Task CheckLoopsAsync(Instant now, CancellationToken cancellationToken)
    {
        await traffic.BackfillLoopsAsync(new(now), cancellationToken);
        await loops.CheckAsync(now, cancellationToken);
    }

    private async Task<bool> CheckAsync(
        string name,
        Func<Instant, CancellationToken, Task> check,
        Instant asOf,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await check(asOf, cancellationToken);
            return true;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(
                "{Check} check failed: {ErrorType}. Retrying next hour.",
                name,
                error.GetType().Name
            );
            return false;
        }
    }

    private async Task CompactTrafficAsync(Instant now, CancellationToken cancellationToken)
    {
        var hours = await traffic.PendingAsync(new(now), cancellationToken);
        var pending = 0;
        foreach (var start in hours)
        {
            try
            {
                var outcome = await traffic.CompactAsync(new(start, now), cancellationToken);
                if (outcome == Outcome.AlreadyPruned)
                {
                    logger.LogWarning(
                        "Traffic hour {Hour} has changes after pruning. Exact replacement is unavailable; retaining remaining detail.",
                        start
                    );
                }
                if (outcome == Outcome.AwaitingProcessing)
                {
                    pending++;
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Traffic hour {Hour} failed: {ErrorType}. Retrying next hour.",
                    start,
                    error.GetType().Name
                );
            }
        }
        if (pending > 0)
        {
            logger.LogWarning(
                "{Count} traffic hours still await processing. Their detail is not eligible for cleanup.",
                pending
            );
        }
        var legacy = await traffic.PendingQualityAsync(new(now), cancellationToken);
        var backfilled = 0;
        foreach (var start in legacy)
        {
            try
            {
                if (await traffic.BackfillQualityAsync(new(start, now), cancellationToken))
                {
                    backfilled++;
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Traffic quality detail for {Hour} failed: {ErrorType}. Retrying next hour.",
                    start,
                    error.GetType().Name
                );
            }
        }
        var expired = await traffic.ExpireAsync(new(now), cancellationToken);
        var legacyLinks = await traffic.PendingLinksAsync(new(now), cancellationToken);
        var backfilledLinks = 0;
        foreach (var start in legacyLinks)
        {
            try
            {
                if (await traffic.BackfillLinksAsync(new(start, now), cancellationToken))
                {
                    backfilledLinks++;
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Traffic link detail for {Hour} failed: {ErrorType}. Retrying next hour.",
                    start,
                    error.GetType().Name
                );
            }
        }
        logger.LogInformation(
            "Checked {Hours} traffic hours, backfilled {Backfilled} quality hours, {Links} link hours and expired {Expired} historical hours.",
            hours.Length,
            backfilled,
            backfilledLinks,
            expired
        );
    }
}
