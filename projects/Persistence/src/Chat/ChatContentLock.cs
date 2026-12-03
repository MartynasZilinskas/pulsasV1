using System.Buffers.Binary;
using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Pulsas.Persistence.Chat;

public static class ChatContentLock
{
    public static async Task AcquireAsync(
        TrackingDbContext database,
        Guid contentId,
        CancellationToken cancellationToken
    )
    {
        if (database.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Chat content locking requires the delivery transaction."
            );
        }

        // PostgreSQL keeps two-integer advisory locks separate from the queue's bigint locks.
        var bytes = contentId.ToByteArray();
        var high = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        var low = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        _ = await database
            .PacketContents.Where(row => row.Id == contentId)
            .Select(_ => Lock(high, low))
            .SingleAsync(cancellationToken);
    }

    private static string Lock(int high, int low) => throw new NotSupportedException();

    internal static void Configure(ModelBuilder model)
    {
        var text = new StringTypeMapping("text", DbType.String);
        model
            .HasDbFunction(() => Lock(default, default))
            .HasTranslation(arguments => new SqlUnaryExpression(
                ExpressionType.Convert,
                new SqlFunctionExpression(
                    "pg_advisory_xact_lock",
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
