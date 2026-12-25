using NodaTime;

namespace Pulsas.Persistence.Observers;

public class StoredObserver
{
    public Instant? CreatedAt { get; set; }
    public Instant ModifiedAt { get; set; }
    public required Guid Id { get; set; }
    public required byte[] PublicKey { get; set; }
    public string? Name { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? HardwareModel { get; set; }
    public string? ClientVersion { get; set; }
    public Instant? LastOnlineAt { get; set; }
    public Instant? LastStatusAt { get; set; }
    public Instant? LastStatusArrival { get; set; }
    public long? StatusIntervalSeconds { get; set; }
    public long? LastStatusGapSeconds { get; set; }
    public Instant? OnlineSince { get; set; }
    public long? DeviceUptimeSeconds { get; set; }
    public string? StatusRegionCode { get; set; }
}
