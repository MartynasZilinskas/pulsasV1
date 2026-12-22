using System.Runtime.CompilerServices;
using HotChocolate.CostAnalysis.Types;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("Subscription")]
public class LiveSubscription
{
    [GraphQLIgnore]
    public async IAsyncEnumerable<MeshPacketReception> SubscribeToReceptionsAsync(
        MeshPacketReceptionFilterInput? filter,
        [Service] ILiveSubscriptionSource source,
        [Service] IReceptionLiveReadManager reads,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var normalized = ReceptionBrowserFilter.FromInput(filter).ToFilter();
        await foreach (var id in source.ReadProcessedReceptionsAsync(cancellationToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var row = await reads.ReadMatchingReceptionAsync(id, normalized, timeout.Token);
            if (row is not null)
            {
                yield return new MeshPacketReception(row);
            }
        }
    }

    [Subscribe(With = nameof(SubscribeToReceptionsAsync))]
    public MeshPacketReception? MeshPacketReceptionProcessed(
        [EventMessage] MeshPacketReception row
    ) => row;

    [GraphQLIgnore]
    public IAsyncEnumerable<MeshChannelMessage> SubscribeToMessagesAsync(
        string channelId,
        [Service] ILiveSubscriptionSource source,
        [Service] IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    ) => ReadMessagesAsync(channelId, source.ReadAddedMessagesAsync, reads, cancellationToken);

    [GraphQLIgnore]
    public IAsyncEnumerable<MeshChannelMessage> SubscribeToMessageUpsertsAsync(
        string channelId,
        [Service] ILiveSubscriptionSource source,
        [Service] IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    ) => ReadMessagesAsync(channelId, source.ReadUpsertedMessagesAsync, reads, cancellationToken);

    private static async IAsyncEnumerable<MeshChannelMessage> ReadMessagesAsync(
        string channelId,
        Func<Guid, CancellationToken, IAsyncEnumerable<Guid>> hints,
        IMeshChannelReadManager reads,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var channel = ParseChannel(channelId);
        await foreach (var id in hints(channel, cancellationToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            // Same projection as the message loader. Check membership and visibility before
            // yielding, so a stale hint does not send even an empty event to the browser.
            var rows = await reads.ReadPublicMessagesByIdAsync([id], timeout.Token);
            if (rows is [{ } row] && row.ChannelId == channel)
            {
                yield return new MeshChannelMessage(row);
            }
        }
    }

    [Subscribe(With = nameof(SubscribeToMessagesAsync))]
    [Cost(10)]
    public MeshChannelMessage? MeshChannelMessageAdded(
        [GraphQLType(typeof(NonNullType<IdType>))] string channelId,
        [EventMessage] MeshChannelMessage message
    ) => message;

    [Subscribe(With = nameof(SubscribeToMessageUpsertsAsync))]
    [Cost(10)]
    public MeshChannelMessage? MeshChannelMessageUpserted(
        [GraphQLType(typeof(NonNullType<IdType>))] string channelId,
        [EventMessage] MeshChannelMessage message
    ) => message;

    private static Guid ParseChannel(string channelId) =>
        Guid.TryParse(channelId, out var id)
            ? id
            : throw ReceptionBrowserCursor.Error("INVALID_INPUT", "Expected a channel UUID.");

    [GraphQLIgnore]
    public IAsyncEnumerable<Guid> SubscribeToNodesAsync(
        [Service] ILiveSubscriptionSource source,
        CancellationToken cancellationToken
    ) => source.ReadChangedNodesAsync(cancellationToken);

    [Subscribe(With = nameof(SubscribeToNodesAsync))]
    [Cost(10)]
    public Task<MeshNode?> MeshNodeChangedAsync(
        [EventMessage] Guid id,
        [Service] MeshNodeByIdDataLoader nodes,
        CancellationToken cancellationToken
    ) => nodes.LoadAsync(id, cancellationToken);

    [GraphQLIgnore]
    public async IAsyncEnumerable<MeshObserverChanged> SubscribeToObserversAsync(
        [Service] ILiveSubscriptionSource source,
        [Service] IReceptionLiveReadManager reads,
        [Service] IClock clock,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (var id in source.ReadChangedObserversAsync(cancellationToken))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            // One observer row read per committed change; packet history is never part of the event.
            var row = await reads.ReadObserverAsync(id, timeout.Token);
            if (row is not null)
            {
                yield return new MeshObserverChanged(row, clock.GetCurrentInstant());
            }
        }
    }

    [Subscribe(With = nameof(SubscribeToObserversAsync))]
    [Cost(10)]
    public Task<MeshObserverChanged?> MeshObserverChangedAsync(
        [EventMessage] MeshObserverChanged changed
    ) => Task.FromResult<MeshObserverChanged?>(changed);
}
