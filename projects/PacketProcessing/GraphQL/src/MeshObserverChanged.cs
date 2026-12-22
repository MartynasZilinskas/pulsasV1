using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("MeshObserverChanged")]
public class MeshObserverChanged(ObserverRow row, Instant now)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;

    public string PublicKey => Convert.ToHexStringLower(row.PublicKey);
    public string? Name => row.Name;

    [GraphQLDescription("Region of the latest status topic, null without a status report.")]
    public string? RegionCode => row.StatusRegionCode;

    [GraphQLDescription(
        "Latest reported presence. An online report expires after one minute; packet traffic alone is not presence."
    )]
    public MeshObserverStatus Status => ObserverPresence.Status(row, now);

    public Instant? LastStatusAt => row.LastStatusAt;

    [GraphQLDescription(
        "Seconds since the first consecutive accepted online report, null unless currently online. Not device boot time."
    )]
    public long? UptimeSeconds => ObserverPresence.UptimeSeconds(row, now);

    [GraphQLDescription(
        "Seconds since boot in the last valid device report, independent of connectivity."
    )]
    public long? DeviceUptimeSeconds => row.DeviceUptimeSeconds;
}
