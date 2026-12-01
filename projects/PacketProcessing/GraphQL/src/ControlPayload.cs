namespace Pulsas.PacketProcessing.GraphQL;

public record ControlPayload(
    int Type,
    ControlSubtype? Subtype,
    [property: GraphQLDescription(
        "The full first byte, including the subtype and low-nibble flags."
    )]
        int? SubtypeCode,
    [property: GraphQLDescription(
        "Null unless this is a well-formed discovery request or response."
    )]
        IControlDiscovery? Discovery = null
) : IPacketPayload, IDecodedPayload;
