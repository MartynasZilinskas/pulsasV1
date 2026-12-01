namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLDescription(
    "Unsigned claims in a MeshCore discovery response, not verified node identity."
)]
public record ControlDiscoveryResponse(
    long Tag,
    int ClaimedRoleCode,
    [property: GraphQLDescription(
        "SNR in dB reported by the responder for the request, not the observer's SNR for this reception."
    )]
        double ReportedSnrDb,
    [property: GraphQLDescription(
        "Claimed 32-byte public key, or null for a prefix-only response."
    )]
        string? PublicKey,
    [property: GraphQLDescription("Claimed 8-byte key prefix, or null for a full-key response.")]
        string? PublicKeyPrefix
) : IControlDiscovery;
