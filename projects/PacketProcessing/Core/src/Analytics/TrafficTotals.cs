using System.Text.Json;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Core.Paths;

namespace Pulsas.PacketProcessing.Core.Analytics;

internal class TrafficTotals
{
    private readonly HashSet<Guid> packets = [];
    private readonly HashSet<Guid> payloads = [];
    private readonly HashSet<Guid> nonAdvert = [];
    private readonly Dictionary<string, long> types = [];
    private readonly Dictionary<string, long> routes = [];
    private readonly SortedDictionary<int, PathEvidenceManager.Counts> widths = [];
    private readonly Signal rssi = new();
    private readonly Signal snr = new();
    private long receptions;

    public int NonAdvertPayloads => nonAdvert.Count;

    public void Add(
        Guid? packet,
        Guid? content,
        PacketType? type,
        RouteType? route,
        int? strength,
        double? noise
    )
    {
        receptions++;
        if (packet is { } id)
        {
            packets.Add(id);
        }
        if (content is { } payload)
        {
            payloads.Add(payload);
            if (
                route is RouteType.Flood or RouteType.TransportFlood
                && type is not (PacketType.Trace or PacketType.Advert)
            )
            {
                nonAdvert.Add(payload);
            }
        }
        var kind = type?.ToString() ?? "Unlinked";
        var routing = route?.ToString() ?? "Unlinked";
        types[kind] = types.GetValueOrDefault(kind) + 1;
        routes[routing] = routes.GetValueOrDefault(routing) + 1;
        rssi.Add(strength);
        snr.Add(noise);
    }

    public PathEvidenceManager.Counts Quality(int width)
    {
        if (!widths.TryGetValue(width, out var counts))
        {
            widths[width] = counts = new();
        }
        return counts;
    }

    public void IncludeQuality(int width, PathEvidenceManager.Counts counts) =>
        Quality(width).Merge(counts);

    public void IncludeQuality(TrafficTotals observer)
    {
        foreach (var (width, counts) in observer.widths)
        {
            Quality(width).Merge(counts);
        }
    }

    public string Serialize() =>
        JsonSerializer.Serialize(
            new
            {
                Receptions = receptions,
                WirePackets = packets.Count,
                Payloads = payloads.Count,
                NonAdvertPayloads,
                Types = types,
                Routes = routes,
                Rssi = rssi,
                Snr = snr,
                Quality = widths.Select(w => w.Value.Build(w.Key)),
            }
        );

    private class Signal
    {
        public long Count { get; private set; }
        public double? Minimum { get; private set; }
        public double? Maximum { get; private set; }

        public void Add(double? sample)
        {
            if (sample is not { } value || !double.IsFinite(value))
            {
                return;
            }
            Count++;
            Minimum = Math.Min(Minimum ?? value, value);
            Maximum = Math.Max(Maximum ?? value, value);
        }
    }
}
