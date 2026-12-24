using System.Globalization;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Nodes;

namespace Pulsas.PacketProcessing.Core.Nodes;

public static class NodeLifecycleConfiguration
{
    public static NodeLifecyclePolicy Read(Func<string, string?> setting) =>
        new(
            ReadRole("Repeater", setting),
            ReadRole("RoomServer", setting),
            ReadRole("Sensor", setting),
            ReadRole("Companion", setting)
        );

    private static NodeExpiry ReadRole(string role, Func<string, string?> setting)
    {
        var prefix = $"NodeLifecycle:{role}";
        var stale = ReadDuration(
            "StaleAfter",
            role == "Companion" ? Duration.FromDays(30) : Duration.FromHours(50)
        );
        var pending = ReadDuration(
            "PendingAfter",
            Duration.FromDays(role == "Companion" ? 90 : 30)
        );
        var grace = ReadDuration("GracePeriod", Duration.FromDays(14));
        if (
            stale >= pending
            || pending > Instant.MaxValue - Instant.FromUnixTimeSeconds(uint.MaxValue) - grace
        )
        {
            throw new InvalidOperationException(
                $"{prefix} requires StaleAfter < PendingAfter and a representable deletion date."
            );
        }
        return new(stale, pending, grace);

        Duration ReadDuration(string field, Duration fallback)
        {
            var key = $"{prefix}:{field}";
            if (setting(key) is not { } value)
            {
                return fallback;
            }
            if (
                !TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out var span)
                || span <= TimeSpan.Zero
            )
            {
                throw new InvalidOperationException(
                    $"{key} must be a positive duration ([days.]hh:mm:ss)."
                );
            }
            return Duration.FromTimeSpan(span);
        }
    }
}
