using System.Globalization;

namespace Pulsas.Gateway.ApiService;

internal class MapConfiguration(MapCenter? initialCenter)
{
    public MapCenter? InitialCenter { get; } = initialCenter;

    internal static MapConfiguration Read(IConfiguration configuration)
    {
        var center = configuration.GetSection("Gateway:InitialMapCenter");
        if (!center.Exists())
        {
            return new(null);
        }

        if (
            center.Value is not null
            || !TryCoordinate(center["Latitude"], 90, out var latitude)
            || !TryCoordinate(center["Longitude"], 180, out var longitude)
        )
        {
            throw new InvalidOperationException(
                "Gateway:InitialMapCenter requires finite Latitude and Longitude within [-90, 90] and [-180, 180]."
            );
        }

        return new(new(latitude, longitude));
    }

    private static bool TryCoordinate(string? text, double limit, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
        && value >= -limit
        && value <= limit;
}
