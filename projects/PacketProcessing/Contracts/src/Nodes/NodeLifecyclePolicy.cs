using Funcky.Monads;
using NodaTime;
using Pulsas.MeshCore.Nodes;

namespace Pulsas.PacketProcessing.Contracts.Nodes;

public record NodeLifecyclePolicy(
    NodeExpiry Repeater,
    NodeExpiry RoomServer,
    NodeExpiry Sensor,
    NodeExpiry Companion
)
{
    public Option<NodeLifecycle> Evaluate(
        NodeRole? role,
        long? advertTimestamp,
        bool actsAsObserver,
        Instant now
    )
    {
        if (actsAsObserver || advertTimestamp is not { } seconds)
        {
            return default;
        }
        var limits = role switch
        {
            NodeRole.Repeater => Repeater,
            NodeRole.RoomServer => RoomServer,
            NodeRole.Sensor => Sensor,
            NodeRole.Client => Companion,
            _ => null,
        };
        if (limits is null)
        {
            return default;
        }
        var advert = Instant.FromUnixTimeSeconds(seconds);
        var stale = advert + limits.StaleAfter;
        var pending = advert + limits.PendingAfter;
        var delete = pending + limits.GracePeriod;
        var state =
            now >= delete ? NodeLifecycleState.DeletionDue
            : now >= pending ? NodeLifecycleState.PendingDeletion
            : now >= stale ? NodeLifecycleState.Stale
            : NodeLifecycleState.Active;
        return Option.Some(new NodeLifecycle(state, now, advert, stale, pending, delete));
    }
}

public record NodeExpiry(Duration StaleAfter, Duration PendingAfter, Duration GracePeriod);

public enum NodeLifecycleState
{
    Active,
    Stale,
    PendingDeletion,
    DeletionDue,
}

public record NodeLifecycle(
    NodeLifecycleState State,
    Instant AsOf,
    Instant AdvertAt,
    Instant StaleAt,
    Instant PendingAt,
    Instant DeleteAt
);
