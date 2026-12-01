using Pulsas.Persistence.Packets;

namespace Pulsas.PacketProcessing.Core.Interpretation;

// Shares the delivery context. Call only while holding the content group's queue head.
public interface IPacketPayloadManager
{
    void Interpret(StoredPacketContent content, CancellationToken cancellationToken);
}
