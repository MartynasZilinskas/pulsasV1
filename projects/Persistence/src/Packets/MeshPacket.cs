using Pulsas.MeshCore.Packets;
using Pulsas.Persistence.Scopes;

namespace Pulsas.Persistence.Packets;

public class MeshPacket
{
    public required Guid Id { get; set; }
    public Guid ContentId { get; set; }
    public bool RetentionDeferred { get; set; }
    public StoredPacketContent Content { get; set; } = null!;
    public Guid? LastPathStepId { get; set; }
    public required byte[] PacketHash { get; set; }
    public required string ShortHash { get; set; }
    public string? DisplayAlias { get; set; }
    public required byte[] PayloadHash { get; set; }
    public PacketType Type { get; set; }
    public RouteType RouteType { get; set; }
    public byte[]? TransportCodes { get; set; }
    public short PathPrefixWidth { get; set; }
    public required byte[] RawPacket { get; set; }
    public string[]? PathPrefixes { get; set; }
    public short? TraceProgressLength { get; set; }
    public Guid? ScopeId { get; set; }
    public TransportScope? Scope { get; set; }
    public ScopeResolutionStatus ScopeResolutionStatus { get; set; } =
        ScopeResolutionStatus.NotAssessed;
}
