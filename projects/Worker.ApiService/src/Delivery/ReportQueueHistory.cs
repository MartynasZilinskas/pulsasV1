using Npgmq;
using Npgsql;

namespace Pulsas.Worker.ApiService.Delivery;

// Operates only on PGMQ history tables, on the connection holding the delivery transaction.
internal class ReportQueueHistory(
    NpgsqlConnection connection,
    NpgmqClient queue,
    ReportDeliveryOptions options
)
{
    public async Task AddQuarantineAsync(
        QuarantinedReport report,
        CancellationToken cancellationToken
    )
    {
        var table = $"q_{options.QuarantineQueue}";
        await LockAsync(table, cancellationToken);
        await queue.SendAsync(options.QuarantineQueue, report, cancellationToken);
        await TrimAsync(table, "msg_id DESC", options.QuarantineRetentionCount, cancellationToken);
    }

    public async Task ArchiveAsync(string queueName, long id, CancellationToken cancellationToken)
    {
        var table = $"a_{queueName}";
        await LockAsync(table, cancellationToken);
        if (!await queue.ArchiveAsync(queueName, id, cancellationToken))
        {
            throw new InvalidOperationException("Claimed queue message was not archived.");
        }
        // PGMQ defaults archived_at to the transaction start, not the serialized archive write.
        await using var stamp = new NpgsqlCommand(
            $"UPDATE {HistoryRelation(table)} SET archived_at = clock_timestamp() WHERE msg_id = @id",
            connection
        );
        stamp.Parameters.AddWithValue("id", id);
        if (await stamp.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Claimed queue message is missing from its archive."
            );
        }
        await TrimAsync(
            table,
            "archived_at DESC, msg_id DESC",
            options.ArchiveRetentionCount,
            cancellationToken
        );
    }

    private async Task LockAsync(string table, CancellationToken cancellationToken)
    {
        // Every writer locks quarantine before the source archive, and only after application work.
        // The separate trim statement takes a fresh READ COMMITTED snapshot after any lock wait.
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@history, 0))",
            connection
        );
        command.Parameters.AddWithValue("history", $"pulsas:pgmq:{table}");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task TrimAsync(
        string table,
        string order,
        int keep,
        CancellationToken cancellationToken
    )
    {
        var history = HistoryRelation(table);
        await using var command = new NpgsqlCommand(
            $"""
            DELETE FROM {history}
            WHERE msg_id IN (SELECT msg_id FROM {history} ORDER BY {order} OFFSET @keep)
            """,
            connection
        );
        command.Parameters.AddWithValue("keep", keep);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string HistoryRelation(string table)
    {
        using var builder = new NpgsqlCommandBuilder();
        return $"pgmq.{builder.QuoteIdentifier(table)}";
    }
}
