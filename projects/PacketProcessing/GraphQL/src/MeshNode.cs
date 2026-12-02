using static Pulsas.PacketProcessing.Contracts.Nodes.INodeRegistryReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshNode(RegistryNode row)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public string PublicKey => row.PublicKey;
    public string? Name => row.Name;
    public LegacyNodeRole? Role => (LegacyNodeRole?)row.Role;
    public string SourceType => row.SourceType;
    public NodeLocation? Location => row.Location;
}
