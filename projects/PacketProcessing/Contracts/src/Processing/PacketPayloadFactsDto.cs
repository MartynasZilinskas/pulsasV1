using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.Control;

namespace Pulsas.PacketProcessing.Contracts.Processing;

// Persisted, context-free projection. A null result on the content row means pending.
public record PacketPayloadFactsDto(
    string? DestinationHash = null,
    string? SourceHash = null,
    string? ChecksumHex = null,
    string? PublicKey = null,
    AdvertPayloadFacts? Advert = null,
    TracePayloadFacts? Trace = null,
    MultipartPayloadFacts? Multipart = null,
    ControlPayloadFacts? Control = null
);

public record AdvertPayloadFacts(
    uint Timestamp,
    string? Name,
    int? RoleCode,
    int? LatitudeMicrodegrees = null,
    int? LongitudeMicrodegrees = null,
    SensorReading? Sensor = null
);

public record TracePayloadFacts(uint? Tag, byte? Flags);

public record MultipartPayloadFacts(int Remaining, int PayloadType, string? ChecksumHex);

public record ControlPayloadFacts(
    int SubtypeCode,
    ControlSubtype Subtype,
    ControlRequestFacts? Request = null,
    ControlResponseFacts? Response = null
);

public record ControlRequestFacts(uint Tag, byte RoleFilter, bool PrefixOnly, uint? Since);

public record ControlResponseFacts(
    uint Tag,
    int ClaimedRoleCode,
    double ReportedSnrDb,
    string Key,
    bool IsKeyPrefix
);
