namespace Pulsas.PacketProcessing.GraphQL;

public interface ILiveSubscriptionSource
{
    IAsyncEnumerable<Guid> ReadProcessedReceptionsAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<Guid> ReadAddedMessagesAsync(
        Guid channelId,
        CancellationToken cancellationToken
    );
    IAsyncEnumerable<Guid> ReadUpsertedMessagesAsync(
        Guid channelId,
        CancellationToken cancellationToken
    );
    IAsyncEnumerable<Guid> ReadChangedNodesAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<Guid> ReadChangedObserversAsync(CancellationToken cancellationToken);
}
