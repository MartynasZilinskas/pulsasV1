using System.Collections.Immutable;

namespace Pulsas.MeshCore.Payloads.Control;

// Subtype retains the original full-byte encoding for existing callers.
public record ControlPayload(ControlSubtype Subtype, ImmutableArray<byte> Body)
{
    public byte SubtypeCode => (byte)Subtype;
    public ControlSubtype WireSubtype => (ControlSubtype)(SubtypeCode >> 4);
    public ControlDiscovery? Discovery => ControlCodec.DecodeDiscovery(this);
}
