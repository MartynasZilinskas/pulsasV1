using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.TrafficGenerator.Simulation;

public record NetworkInventory(
    ImmutableArray<NetworkNode> Nodes,
    int PrefixWidth = 2,
    int AdvertWeight = 1,
    int ChatWeight = 0,
    ImmutableArray<NetworkInventory.DeviceChange> Changes = default
)
{
    public record DeviceChange(
        int Round,
        string Node,
        bool? Radio = null,
        bool? Forwarding = null,
        bool? Reporting = null,
        int? PublishDelayMilliseconds = null
    );

    public static NetworkInventory Load(string path) =>
        JsonSerializer.Deserialize<NetworkInventory>(
            File.ReadAllText(path),
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                Converters = { new JsonStringEnumConverter<NodeRole>(allowIntegerValues: false) },
            }
        ) ?? throw new InvalidDataException("A network inventory object is required.");
}
