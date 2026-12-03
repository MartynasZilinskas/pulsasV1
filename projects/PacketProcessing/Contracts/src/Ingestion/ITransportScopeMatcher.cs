using Funcky.Monads;
using Pulsas.MeshCore.Packets;

namespace Pulsas.PacketProcessing.Contracts.Ingestion;

public interface ITransportScopeMatcher
{
    Option<string> MatchPublicScope(MeshCorePacket packet);
}
