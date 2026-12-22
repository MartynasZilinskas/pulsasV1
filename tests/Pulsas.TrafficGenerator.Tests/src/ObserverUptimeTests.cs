using System.Text.Json;
using Xunit;

namespace Pulsas.TrafficGenerator.Tests;

public class ObserverUptimeTests
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static readonly long MinimumBootSeconds = 2 * 60 * 60;
    private static readonly long MaximumBootSeconds = 45 * 24 * 60 * 60;

    [Theory]
    [InlineData("online")]
    [InlineData("offline")]
    public void Status_reports_realistic_device_uptime_seconds(string state)
    {
        var observer = new ObserverIdentity(Key, "synthetic-observer-1");
        var at = DateTimeOffset.UtcNow;
        using var report = JsonDocument.Parse(ObserverReports.Status(observer, state, at));
        var uptime = report.RootElement.GetProperty("stats").GetProperty("uptime_secs");

        Assert.Equal(JsonValueKind.Number, uptime.ValueKind);
        Assert.InRange(uptime.GetInt64(), MinimumBootSeconds, MaximumBootSeconds + 3_600);
    }

    [Fact]
    public void Uptime_is_stable_per_public_key_and_grows_with_elapsed_time()
    {
        var first = new ObserverIdentity(Key, "synthetic-observer-1");
        var recreated = new ObserverIdentity(Key, "renamed-observer", Model: "Heltec V3");
        var at = DateTimeOffset.UtcNow;

        Assert.Equal(first.SyntheticUptimeSeconds(at), recreated.SyntheticUptimeSeconds(at));
        Assert.Equal(
            first.SyntheticUptimeSeconds(at) + 90,
            first.SyntheticUptimeSeconds(at.AddSeconds(90))
        );
    }

    [Fact]
    public void Uptime_is_zero_before_the_synthetic_boot()
    {
        var observer = new ObserverIdentity(Key, "synthetic-observer-1");
        using var report = JsonDocument.Parse(
            ObserverReports.Status(
                observer,
                "online",
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)
            )
        );

        Assert.Equal(
            0,
            report.RootElement.GetProperty("stats").GetProperty("uptime_secs").GetInt64()
        );
    }
}
