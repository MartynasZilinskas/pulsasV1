using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Pulsas.Persistence;

public static class LiveNotifications
{
    public const string ReceptionProcessed = "pulsas_v1_reception_processed";
    public const string ChannelMessageAdded = "pulsas_v1_channel_message_added";
    public const string ChannelMessageUpserted = "pulsas_v1_channel_message_upserted";
    public const string NodeChanged = "pulsas_v1_node_changed";
    public const string ObserverChanged = "pulsas_v1_observer_changed";

    public static Task PublishAsync(
        TrackingDbContext database,
        Guid receptionId,
        string topic,
        string payload,
        CancellationToken cancellationToken
    ) =>
        // Anchor the function projection to the reception whose work is being finalized.
        PublishAsync(
            database,
            database.MeshPacketReceptions.Where(row => row.Id == receptionId),
            topic,
            payload,
            cancellationToken
        );

    public static async Task PublishObserverAsync(
        TrackingDbContext database,
        Guid observerId,
        bool created,
        CancellationToken cancellationToken
    )
    {
        // Status reports have no reception; anchor the projection to the observer row instead.
        var observer = database.Observers.Where(row => row.Id == observerId);
        await PublishAsync(
            database,
            observer,
            ObserverChanged,
            observerId.ToString("D"),
            cancellationToken
        );
        if (created)
        {
            _ = await database
                .MeshNodes.Where(node => observer.Any(row => row.PublicKey == node.PublicKey))
                .Select(node => Notify(NodeChanged, node.Id.ToString()))
                .SingleAsync(cancellationToken);
        }
    }

    private static async Task PublishAsync<TEntity>(
        TrackingDbContext database,
        IQueryable<TEntity> anchor,
        string topic,
        string payload,
        CancellationToken cancellationToken
    )
        where TEntity : class
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Live notifications require the delivery transaction."
            );
        }

        _ = await anchor.Select(_ => Notify(topic, payload)).SingleAsync(cancellationToken);
    }

    private static string Notify(string topic, string payload) => throw new NotSupportedException();

    internal static void Configure(ModelBuilder model)
    {
        var text = new StringTypeMapping("text", System.Data.DbType.String);
        // pg_notify returns void. Casting makes the result readable by EF without faking a value.
        model
            .HasDbFunction(() => Notify(string.Empty, string.Empty))
            .HasTranslation(arguments => new SqlUnaryExpression(
                ExpressionType.Convert,
                new SqlFunctionExpression(
                    "pg_notify",
                    arguments,
                    false,
                    [false, false],
                    typeof(string),
                    text
                ),
                typeof(string),
                text
            ));
    }
}
