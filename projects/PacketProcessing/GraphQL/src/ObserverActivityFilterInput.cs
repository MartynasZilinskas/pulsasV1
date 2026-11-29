namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("MeshObserverActivityFilterInput")]
public record ObserverActivityFilterInput(
    IReadOnlyList<string>? RegionCodes,
    IReadOnlyList<LegacyPacketType>? PacketTypes
);
