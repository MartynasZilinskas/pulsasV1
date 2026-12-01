using System.Collections.Immutable;
using Pulsas.MeshCore.Packets;

namespace Pulsas.PacketProcessing.Contracts.Processing;

public union PacketOutcome(
    PacketOutcome.Absent,
    PacketOutcome.InvalidHex,
    PacketOutcome.Malformed,
    PacketOutcome.Decoded
)
{
    public record Absent;

    public record InvalidHex;

    public record Malformed(ImmutableArray<byte> Raw, PacketDecodeError Error);

    public record Decoded(ImmutableArray<byte> Raw, MeshCorePacket Packet);
}
