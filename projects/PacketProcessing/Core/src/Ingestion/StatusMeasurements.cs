using System.Collections.Immutable;
using System.Text.Json;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Telemetry.DeviceMetric;

namespace Pulsas.PacketProcessing.Core.Ingestion;

internal static class StatusMeasurements
{
    // MeshCore stats fields are optional, not a complete snapshot. Prefer valid nested
    // values independently, so a bad optional field never discards the heartbeat.
    internal static ImmutableDictionary<DeviceMetric, decimal> Read(JsonElement root, long? uptime)
    {
        var values = ImmutableDictionary.CreateBuilder<DeviceMetric, decimal>();
        root.TryGetProperty("stats", out var stats);
        if (uptime is { } seconds)
        {
            values.Add(Uptime, seconds);
        }
        ReadNumber(BatteryVoltage, "battery_mv", max: ushort.MaxValue, divisor: 1000);
        ReadNumber(SupplyVoltage, "supply_mv", max: ushort.MaxValue, divisor: 1000);
        ReadNumber(BatteryLevel, "battery_percent", max: 100, integral: false);
        ReadNumber(Charging, "charging", max: 1);
        ReadNumber(Temperature, "temperature_c", min: -273.15m, max: 327.67m, integral: false);
        ReadNumber(NoiseFloor, "noise_floor", min: -140, max: 10, integral: false);
        ReadNumber(QueueLength, "queue_len", max: byte.MaxValue);
        ReadNumber(ErrorFlags, "errors", max: ushort.MaxValue);
        ReadNumber(TransmitAirtime, "tx_air_secs");
        ReadNumber(ReceiveAirtime, "rx_air_secs");
        ReadNumber(ReceiveErrors, "recv_errors");
        ReadNumber(PacketsSent, "packets_sent", alternate: "sent");
        ReadNumber(PacketsReceived, "packets_recv", alternate: "recv");
        ReadNumber(FloodSent, "flood_tx");
        ReadNumber(FloodReceived, "flood_rx");
        ReadNumber(DirectSent, "direct_tx");
        ReadNumber(DirectReceived, "direct_rx");
        return values.ToImmutable();

        void ReadNumber(
            DeviceMetric metric,
            string key,
            decimal min = 0,
            decimal max = uint.MaxValue,
            bool integral = true,
            decimal divisor = 1,
            string? alternate = null
        )
        {
            if (
                (
                    Parse(stats, key)
                    ?? Parse(stats, alternate)
                    ?? Parse(root, key)
                    ?? Parse(root, alternate)
                ) is
                { } value
            )
            {
                values.Add(metric, value / divisor);
            }

            decimal? Parse(JsonElement parent, string? field)
            {
                if (
                    field is null
                    || parent.ValueKind != JsonValueKind.Object
                    || !parent.TryGetProperty(field, out var item)
                )
                {
                    return null;
                }
                if (
                    metric == Charging
                    && item.ValueKind is JsonValueKind.True or JsonValueKind.False
                )
                {
                    return item.GetBoolean() ? 1 : 0;
                }
                return
                    item.ValueKind == JsonValueKind.Number
                    && item.TryGetDecimal(out var number)
                    && number >= min
                    && number <= max
                    && (!integral || decimal.IsInteger(number))
                    ? number
                    : null;
            }
        }
    }
}
