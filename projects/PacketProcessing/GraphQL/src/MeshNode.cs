using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Nodes;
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

    [GraphQLDescription(
        "Whether an observer has this node's full public key, regardless of connectivity."
    )]
    public bool ActsAsObserver => row.ActsAsObserver;

    [GraphQLDescription(
        "Whether metadata from a signature-verified advert has been accepted for this node."
    )]
    public bool HasAcceptedAdvert => row.HasAcceptedAdvert;

    [GraphQLDescription(
        "Accepted signed advert age, not reachability. No expiry schedule for observers, unknown roles or nodes without an accepted advert."
    )]
    public NodeLifecycle? GetLifecycle(
        [Service] NodeLifecyclePolicy policy,
        [Service] IClock clock
    ) =>
        policy
            .Evaluate(
                row.Role,
                row.AdvertMetadataTimestamp,
                row.ActsAsObserver,
                clock.GetCurrentInstant()
            )
            .Match<NodeLifecycle?>(none: () => null, some: value => value);

    [GraphQLDescription("Latest server arrival of a verified advert from this node, if known.")]
    [Cost(10)]
    public async Task<Instant?> GetLastReceivedAtAsync(
        LastReceptionByPublicKeyDataLoader receptions,
        CancellationToken cancellationToken
    ) => (await receptions.LoadAsync(PublicKey, cancellationToken))?.ArrivedAt;

    [Cost(10)]
    public Task<Observer?> GetObserverAsync(
        ObserverByPublicKeyDataLoader observers,
        CancellationToken cancellationToken
    ) =>
        ActsAsObserver
            ? observers.LoadAsync(PublicKey, cancellationToken)
            : Task.FromResult<Observer?>(null);

    public LegacyNodeRole? Role => (LegacyNodeRole?)row.Role;
    public string SourceType => row.SourceType;
    public NodeLocation? Location => row.Location;

    [GraphQLDescription("Region assigned to the node's location, or null if unassigned.")]
    public string? RegionCode => row.RegionCode;
}
