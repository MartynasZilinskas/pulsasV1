using System.Collections.Immutable;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.MeshCore.Payloads.Control;

public record DiscoveryResponse(
    uint Tag,
    NodeRole ClaimedRole,
    double ReportedSnrDb,
    ImmutableArray<byte> Key
)
{
    public bool IsKeyPrefix => Key.Length == 8;
}
