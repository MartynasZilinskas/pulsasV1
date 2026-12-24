using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.ApiService.Delivery;

public class HourlyCompaction(
    IClock clock,
    ITrafficCompactionManager traffic,
    IPacketRetentionManager packets,
    IIdentityDeletionManager identities,
    ILogger<HourlyCompaction> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LocalDate? lastCleanup = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetCurrentInstant();
            try
            {
                await CompactTrafficAsync(now, stoppingToken);
                var today = now.InUtc().Date;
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
        var expired = await traffic.ExpireAsync(new(now), cancellationToken);
        logger.LogInformation(
            "Checked {Hours} traffic hours and expired {Expired} historical hours.",
            hours.Length,
            expired
        );
    }
}
