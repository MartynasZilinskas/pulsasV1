using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using static Pulsas.PacketProcessing.Contracts.Analytics.ITrafficCompactionManager;

namespace Pulsas.Worker.ApiService.Delivery;

public class HourlyCompaction(
    IClock clock,
    ITrafficCompactionManager traffic,
    ILogger<HourlyCompaction> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetCurrentInstant();
            try
            {
                await CompactTrafficAsync(now, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(
                    "Traffic compaction run failed: {ErrorType}. Retrying next hour.",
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
                if (
                    await traffic.CompactAsync(new(start, now), cancellationToken)
                    == Outcome.AwaitingProcessing
                )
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
