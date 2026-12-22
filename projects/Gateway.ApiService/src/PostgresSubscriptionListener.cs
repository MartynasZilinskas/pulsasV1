using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Npgsql;
using Pulsas.PacketProcessing.GraphQL;
using Pulsas.Persistence;

namespace Pulsas.Gateway.ApiService;

internal class PostgresSubscriptionListener(
    string connectionString,
    ILogger<PostgresSubscriptionListener> logger
) : BackgroundService, ILiveSubscriptionSource
{
    private readonly object gate = new();
    private readonly HashSet<Subscriber> subscribers = [];
    private TaskCompletionSource readiness = NewReadiness();

    private static TaskCompletionSource NewReadiness() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Listening
    {
        get
        {
            lock (gate)
            {
                return readiness.Task;
            }
        }
    }

    private class Subscriber(string topic, Guid? channelId)
    {
        public string Topic { get; } = topic;
        public Guid? ChannelId { get; } = channelId;
        public Channel<Guid> Queue { get; } =
            Channel.CreateBounded<Guid>(
                new BoundedChannelOptions(32)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                }
            );
        public bool Interrupted { get; set; }
    }

    public IAsyncEnumerable<Guid> ReadProcessedReceptionsAsync(
        CancellationToken cancellationToken
    ) => ReadAsync(LiveNotifications.ReceptionProcessed, null, cancellationToken);

    public IAsyncEnumerable<Guid> ReadAddedMessagesAsync(
        Guid channelId,
        CancellationToken cancellationToken
    ) => ReadAsync(LiveNotifications.ChannelMessageAdded, channelId, cancellationToken);

    public IAsyncEnumerable<Guid> ReadUpsertedMessagesAsync(
        Guid channelId,
        CancellationToken cancellationToken
    ) => ReadAsync(LiveNotifications.ChannelMessageUpserted, channelId, cancellationToken);

    public IAsyncEnumerable<Guid> ReadChangedNodesAsync(CancellationToken cancellationToken) =>
        ReadAsync(LiveNotifications.NodeChanged, null, cancellationToken);

    public IAsyncEnumerable<Guid> ReadChangedObserversAsync(CancellationToken cancellationToken) =>
        ReadAsync(LiveNotifications.ObserverChanged, null, cancellationToken);

    private async IAsyncEnumerable<Guid> ReadAsync(
        string topic,
        Guid? channelId,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        var subscriber = new Subscriber(topic, channelId);
        await Listening.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        lock (gate)
        {
            if (!readiness.Task.IsCompleted)
            {
                throw new InvalidOperationException(
                    "Live notifications are unavailable; refresh and reconnect."
                );
            }
            subscribers.Add(subscriber);
        }

        try
        {
            await foreach (var id in subscriber.Queue.Reader.ReadAllAsync(cancellationToken))
            {
                lock (gate)
                {
                    if (subscriber.Interrupted)
                    {
                        yield break;
                    }
                }
                yield return id;
            }
        }
        finally
        {
            lock (gate)
            {
                subscribers.Remove(subscriber);
            }
        }
    }

    private void Dispatch(object sender, NpgsqlNotificationEventArgs notification)
    {
        var payload = notification.Payload.AsSpan();
        Guid? channelId = null;
        if (
            notification.Channel
            is LiveNotifications.ChannelMessageAdded
                or LiveNotifications.ChannelMessageUpserted
        )
        {
            if (
                payload.Length != 73
                || payload[36] != ':'
                || !Guid.TryParseExact(payload[..36], "D", out var channel)
            )
            {
                return;
            }
            channelId = channel;
            payload = payload[37..];
        }
        if (!Guid.TryParseExact(payload, "D", out var id))
        {
            return;
        }

        lock (gate)
        {
            subscribers.RemoveWhere(subscriber =>
                subscriber.Topic == notification.Channel
                && subscriber.ChannelId == channelId
                && !subscriber.Queue.Writer.TryWrite(id)
                && Interrupt(subscriber)
            );
        }
    }

    private static bool Interrupt(Subscriber subscriber)
    {
        subscriber.Interrupted = true;
        subscriber.Queue.Writer.TryComplete();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = new NpgsqlConnection(connectionString);
                db.Notification += Dispatch;
                await db.OpenAsync(stoppingToken);
                // LISTEN is connection state, not an application data read/write.
                await using var listen = new NpgsqlCommand(
                    $"LISTEN {LiveNotifications.ReceptionProcessed}; LISTEN {LiveNotifications.ChannelMessageAdded}; LISTEN {LiveNotifications.ChannelMessageUpserted}; LISTEN {LiveNotifications.NodeChanged}; LISTEN {LiveNotifications.ObserverChanged};",
                    db
                );
                await listen.ExecuteNonQueryAsync(stoppingToken);
                lock (gate)
                {
                    readiness.TrySetResult();
                }
                while (!stoppingToken.IsCancellationRequested)
                {
                    await db.WaitAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (NpgsqlException error)
            {
                logger.LogWarning(
                    "PostgreSQL live listener interrupted ({ErrorType}).",
                    error.GetType().Name
                );
            }
            finally
            {
                lock (gate)
                {
                    if (readiness.Task.IsCompleted)
                    {
                        readiness = NewReadiness();
                    }
                    foreach (var subscriber in subscribers)
                    {
                        Interrupt(subscriber);
                    }
                    subscribers.Clear();
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
