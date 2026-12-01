using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using Pulsas.Persistence;

namespace Pulsas.Worker.ApiService.Delivery;

internal class ReportQueueReadiness(
    IDbContextFactory<TrackingDbContext> databases,
    IOptions<ReportDeliveryOptions> options
) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken
    )
    {
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await database.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)database.Database.GetDbConnection();
        // Inspect PGMQ infrastructure without adding a probe message or claiming production work.
        await using var command = new NpgsqlCommand(
            """
            SELECT current_setting('transaction_read_only') = 'off'
                AND has_schema_privilege(to_regnamespace('pgmq'), 'USAGE')
                AND NOT EXISTS (
                    SELECT FROM unnest(@relations, @privileges) AS required(name, privilege)
                    CROSS JOIN LATERAL unnest(string_to_array(privilege, ',')) AS access(mode)
                    WHERE to_regclass(name) IS NULL
                       OR NOT has_table_privilege(to_regclass(name), mode)
                )
            """,
            connection
        );
        var queues = options.Value;
        command.Parameters.AddWithValue(
            "relations",
            new[]
            {
                $"pgmq.q_{queues.IngestionQueue}",
                $"pgmq.a_{queues.IngestionQueue}",
                $"pgmq.q_{queues.ContentQueue}",
                $"pgmq.a_{queues.ContentQueue}",
                $"pgmq.q_{queues.QuarantineQueue}",
            }
        );
        command.Parameters.AddWithValue(
            "privileges",
            new[]
            {
                "SELECT,INSERT,UPDATE,DELETE",
                "SELECT,INSERT,UPDATE,DELETE",
                "SELECT,INSERT,UPDATE,DELETE",
                "SELECT,INSERT,UPDATE,DELETE",
                "SELECT,INSERT,DELETE",
            }
        );
        return
            await command.ExecuteScalarAsync(cancellationToken) is true
            && !(await database.Database.GetPendingMigrationsAsync(cancellationToken)).Any()
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Report delivery database is not ready.");
    }
}
