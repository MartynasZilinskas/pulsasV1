using Funcky;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgmq;
using Npgsql;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.Persistence;
using static Pulsas.Worker.ApiService.Delivery.IReportReceiver;

namespace Pulsas.Worker.ApiService.Delivery;

public class ReportReceiver(
    IDbContextFactory<TrackingDbContext> databases,
    IOptions<ReportDeliveryOptions> options
) : IReportReceiver
{
    public async Task<Unit> ReceiveReportAsync(
        ReceiveReportInput input,
        CancellationToken cancellationToken
    )
    {
        await using var database = await databases.CreateDbContextAsync(cancellationToken);
        await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        var parts = input.Topic.Split('/');
        if (
            parts is ["meshcore", var region, var key, "packets" or "status"]
            && key.Length == 64
            && key.All(char.IsAsciiHexDigit)
            && await BlockedReports.IsBlockedAsync(
                database,
                new(input.OriginalReport, new("mqtt", region, key, input.ArrivedAt)),
                parts[3] == "status",
                cancellationToken
            )
        )
        {
            return Unit.Value;
        }
        var queue = new NpgmqClient((NpgsqlConnection)database.Database.GetDbConnection());
        await queue.SendAsync(options.Value.IngestionQueue, input, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return Unit.Value;
    }
}
