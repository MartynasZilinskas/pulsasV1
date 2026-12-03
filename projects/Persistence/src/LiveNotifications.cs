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

    public static async Task PublishAsync(
        TrackingDbContext database,
        Guid receptionId,
        string topic,
        string payload,
        CancellationToken cancellationToken
    )
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Live notifications require the delivery transaction."
            );
        }

        // Anchor the function projection to the reception whose work is being finalized.
        _ = await database
            .MeshPacketReceptions.Where(row => row.Id == receptionId)
            .Select(_ => Notify(topic, payload))
            .SingleAsync(cancellationToken);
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
