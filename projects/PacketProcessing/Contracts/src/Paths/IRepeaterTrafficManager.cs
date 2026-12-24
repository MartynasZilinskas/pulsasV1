using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IRepeaterTrafficManager
{
    record Selection(Guid NodeId, Instant From, Instant To);

    record Traffic(Slice Network, ImmutableArray<Slice> Regions, ImmutableArray<Slice> Scopes);

    record Slice(
        string Key,
        Option<Instant> LastForwardedAt,
        long PayloadCount,
        long WirePacketCount,
        long ReceptionCount,
        long AdvertPayloadCount,
        long AdvertWirePacketCount,
        long AdvertReceptionCount,
        long ObserverCount,
        long FirstHopCount,
        long IntermediateHopCount,
        long LastHopCount,
        long AttributedPayloadCount,
        long TotalPayloadCount,
        long CoveredPayloadCount
    );

    Task<Option<Traffic>> ReadAsync(Selection input, CancellationToken cancellationToken);
}
