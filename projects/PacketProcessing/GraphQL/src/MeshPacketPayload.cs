using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Paths.IMeshPacketPayloadReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshPacketPayload(PayloadRow row) : IMeshPacketPayloadByIdResult
{
    // With the Gateway's 36,000 field budget this permits a detail and its two
    // independently paged children, but not four grouped database reads.
    internal const int ReadCost = 9_001;

    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public string DisplayAlias =>
        row.DisplayAlias ?? throw new InvalidOperationException("Group code was not issued.");
    public LegacyPacketType PayloadType => (LegacyPacketType)row.Type;
    public int PayloadVersion => row.PayloadVersion;
    public long PacketCount => row.PacketCount;
    public long ReceptionCount => row.ReceptionCount;
    public Instant FirstArrivedAt => row.FirstArrivedAt;
    public Instant LastArrivedAt => row.LastArrivedAt;

    [GraphQLDescription(
        "Stored partial payload metadata without packet context. Does not include decrypted message text, chat linkage, or signature status. Null while pending or for unsupported payload versions or types."
    )]
    public IDecodedPayload? DecodedPayload => PacketPayloadProjection.ReadShared(row.FirstPacket);

    [GraphQLDescription(
        "The exact wire packet from the earliest retained reception, by server arrival time. This is not an inference about the original transmission."
    )]
    public MeshPacket FirstPacket => MeshPacket.FromStored(row.FirstPacket);
}
