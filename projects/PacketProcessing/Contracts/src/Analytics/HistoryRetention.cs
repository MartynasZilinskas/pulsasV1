using System.Globalization;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public record HistoryRetention
{
    public const string DetailKey = "Retention:Detail";
    public const string TotalKey = "Retention:Total";

    public HistoryRetention(string? detail = null, string? total = null)
    {
        Detail = Parse(DetailKey, detail, 30);
        Total = Parse(TotalKey, total, 730);
        if (Detail > Total)
        {
            throw new InvalidOperationException($"{DetailKey} must not exceed {TotalKey}.");
        }
    }

    public Duration Detail { get; }
    public Duration Total { get; }

    private static Duration Parse(string key, string? value, int days)
    {
        if (value is null)
        {
            return Duration.FromDays(days);
        }
        if (
            !TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out var span)
            || span <= TimeSpan.Zero
            || Duration.FromTimeSpan(span) > NodaConstants.UnixEpoch - Instant.MinValue
        )
        {
            throw new InvalidOperationException(
                $"{key} must be a positive, representable duration ([days.]hh:mm:ss)."
            );
        }
        return Duration.FromTimeSpan(span);
    }

    public static Instant Hour(Instant time)
    {
        var utc = time.InUtc();
        return Instant.FromUtc(utc.Year, utc.Month, utc.Day, utc.Hour, 0);
    }
}
