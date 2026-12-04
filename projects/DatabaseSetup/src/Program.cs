using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.Persistence;

var builder = Host.CreateApplicationBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("pulsas")
    ?? throw new InvalidOperationException("ConnectionStrings:pulsas is required.");
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
await using var database = new TrackingDbContext(
    TrackingDatabase
        .Configure(new DbContextOptionsBuilder<TrackingDbContext>(), connectionString)
        .Options
);
if (builder.Configuration["PacketSearchBackfill"] is { } backfill)
{
    var after = builder.Configuration.GetValue<Guid?>("PacketSearchAfter");
    var limit = builder.Configuration.GetValue("PacketSearchLimit", 100);
    var (next, unfilled) = backfill switch
    {
        "aliases" => await PacketSearchBackfill.FillAliasesAsync(
            database,
            after,
            limit,
            cancellation.Token
        ),
        "adverts" => await PacketSearchBackfill.FillAdvertsAsync(
            database,
            after,
            limit,
            cancellation.Token
        ),
        "senders" => await PacketSearchBackfill.FillSenderClaimsAsync(
            database,
            after,
            limit,
            cancellation.Token
        ),
        _ => throw new InvalidOperationException(
            "PacketSearchBackfill must be aliases, adverts, or senders."
        ),
    };
    Console.WriteLine($"Next: {next?.ToString() ?? "end"}; unfilled: {unfilled}");
}
else
{
    await database.Database.MigrateAsync(cancellation.Token);
    Console.WriteLine("Pulsas database migrations applied.");
}
