using static Pulsas.PacketProcessing.Contracts.Nodes.INodeRegistryReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshNode(RegistryNode row)
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public string PublicKey => row.PublicKey;

    [GraphQLDescription(
        "Observed path width of the advert supplying the latest accepted metadata, or null without a linked packet."
    )]
    public PathPrefixWidth? AdvertPathPrefixWidth => (PathPrefixWidth?)row.AdvertPathPrefixWidth;

    public string? Name => row.Name;
    public LegacyNodeRole? Role => (LegacyNodeRole?)row.Role;
    public string SourceType => row.SourceType;
    public NodeLocation? Location => row.Location;

    [GraphQLDescription("Region assigned to the node's location, or null if unassigned.")]
    public string? RegionCode => row.RegionCode;
}
