namespace Pulsas.Worker.ApiService;

public record DummyMqttOptions
{
    public string Endpoint { get; init; } = "ws://localhost:9001/mqtt";
    public string Region { get; init; } = "VNO";
    public string[] AdditionalRegions { get; init; } = [];

    internal IEnumerable<string> ReceivingRegions => AdditionalRegions.Prepend(Region);

    public bool IsValid() =>
        Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme is "ws" or "wss"
        && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment)
        && ReceivingRegions.All(region =>
            !string.IsNullOrEmpty(region) && !region.Any(c => c is '/' or '+' or '#' or '\0')
        )
        && ReceivingRegions.Distinct(StringComparer.Ordinal).Count()
            == AdditionalRegions.Length + 1;
}
