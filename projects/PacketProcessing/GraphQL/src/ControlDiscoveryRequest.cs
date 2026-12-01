using NodaTime;

namespace Pulsas.PacketProcessing.GraphQL;

public record ControlDiscoveryRequest(
    long Tag,
    [property: GraphQLDescription("Bitmask with bit n selecting MeshCore role code n.")]
        int RoleFilter,
    bool PrefixOnly,
    [property: GraphQLDescription(
        "Null when the wire timestamp is absent; the Unix epoch represents an explicit zero."
    )]
        Instant? Since
) : IControlDiscovery;
