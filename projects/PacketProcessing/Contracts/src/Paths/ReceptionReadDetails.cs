using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Processing;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public record ReceptionReadDetails(
    ObserverRow? Observer,
    BrokerRow? Broker,
    RegionRow? Region,
    PacketRow? Packet
);

public record ObserverRow(
    Guid Id,
    byte[] PublicKey,
    string? Name,
    Instant ModifiedAt,
    Instant? LastOnlineAt,
    Instant? LastStatusAt = null,
    Instant? OnlineSince = null,
    string? StatusRegionCode = null,
    string? FirmwareVersion = null,
    string? HardwareModel = null,
    string? ClientVersion = null,
    long? DeviceUptimeSeconds = null
)
{
    public static readonly Duration Freshness = Duration.FromMinutes(1);
}

public record BrokerRow(Guid Id, string Name);

public record RegionRow(Guid Id, string Code, string? Name, string CountryCode);

public record PacketRow(
    Guid Id,
    string ShortHash,
    byte[] PacketHash,
    PacketType Type,
    RouteType RouteType,
    short PathPrefixWidth,
    string[]? PathPrefixes,
    short PayloadVersion,
    PacketPayloadFactsDto? PayloadFacts,
    PacketSignatureStatus SignatureStatus,
    Guid? PublicChatMessageId,
    Guid? ContentId = null,
    PacketReceptionStats? Stats = null,
    byte[]? TransportCodes = null,
    string? ResolvedScopeName = null,
    string? DisplayAlias = null
);

public record PacketReceptionStats(long Count, Instant? FirstArrivedAt, Instant? LastArrivedAt);

public enum PacketSignatureStatus
{
    NotChecked,
    Malformed,
    InvalidSignature,
    Verified,
}
