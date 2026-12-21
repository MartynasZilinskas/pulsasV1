using System.Collections.Immutable;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.TrafficGenerator.Simulation;

public record NetworkNode(
    string Id,
    string SigningSeedHex,
    string Name,
    NodeRole Role,
    int? LatitudeMicrodegrees = null,
    int? LongitudeMicrodegrees = null,
    ImmutableArray<NetworkNeighbour> Neighbours = default,
    ObserverConfiguration? Observer = null,
    bool Radio = true,
    bool Forwarding = true,
    bool Reporting = true,
    int PublishDelayMilliseconds = 0
);
