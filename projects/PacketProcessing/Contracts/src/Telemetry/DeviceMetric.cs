namespace Pulsas.PacketProcessing.Contracts.Telemetry;

public enum DeviceMetric
{
    Unknown,
    BatteryVoltage,
    BatteryLevel,
    SupplyVoltage,
    Charging,
    Temperature,
    Uptime,
    NoiseFloor,
    TransmitAirtime,
    ReceiveAirtime,
    QueueLength,
    ErrorFlags,
    ReceiveErrors,
    PacketsSent,
    PacketsReceived,
    FloodSent,
    FloodReceived,
    DirectSent,
    DirectReceived,
}

public enum MeasurementKind
{
    Unknown,
    Gauge,
    Counter,
    Duration,
    State,
}

public static class DeviceMetrics
{
    public static (MeasurementKind Kind, string Unit) Definition(this DeviceMetric metric) =>
        metric switch
        {
            DeviceMetric.BatteryVoltage or DeviceMetric.SupplyVoltage => (
                MeasurementKind.Gauge,
                "V"
            ),
            DeviceMetric.BatteryLevel => (MeasurementKind.Gauge, "%"),
            DeviceMetric.Charging => (MeasurementKind.State, "boolean"),
            DeviceMetric.Temperature => (MeasurementKind.Gauge, "°C"),
            DeviceMetric.NoiseFloor => (MeasurementKind.Gauge, "dBm"),
            DeviceMetric.Uptime => (MeasurementKind.Duration, "s"),
            DeviceMetric.TransmitAirtime or DeviceMetric.ReceiveAirtime => (
                MeasurementKind.Counter,
                "s"
            ),
            DeviceMetric.QueueLength => (MeasurementKind.Gauge, "packets"),
            DeviceMetric.ErrorFlags => (MeasurementKind.State, "bitmask"),
            DeviceMetric.ReceiveErrors => (MeasurementKind.Counter, "errors"),
            DeviceMetric.PacketsSent
            or DeviceMetric.PacketsReceived
            or DeviceMetric.FloodSent
            or DeviceMetric.FloodReceived
            or DeviceMetric.DirectSent
            or DeviceMetric.DirectReceived => (MeasurementKind.Counter, "packets"),
            _ => throw new ArgumentOutOfRangeException(nameof(metric)),
        };
}
