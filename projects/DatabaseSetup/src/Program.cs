using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NodaTime;
using Pulsas.PacketProcessing.Core.Geography;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Regions;

var admin = args.Length > 0 && args[0] == "identity";
if (
    !admin
    && args.Any(a =>
        a.Equals("identity", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--identity", StringComparison.OrdinalIgnoreCase)
        || a.StartsWith("--confirm", StringComparison.OrdinalIgnoreCase)
    )
)
{
    throw new ArgumentException("Use identity as the first argument, without setup flags.");
}
var builder = Host.CreateApplicationBuilder(admin ? [] : args);
var connectionString = builder.Configuration.GetConnectionString("pulsas")
    ?? throw new InvalidOperationException("ConnectionStrings:pulsas is required.");
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
if (admin)
{
    Environment.ExitCode = await IdentityCommand.RunAsync(
        args[1..],
        builder.Configuration,
        connectionString,
        cancellation.Token
    );
    return;
}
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
    var reload = builder.Configuration.GetValue<bool>("ReloadGeography");
    if (!reload)
    {
        var applied = (
            await database.Database.GetAppliedMigrationsAsync(cancellation.Token)
        ).ToArray();
        if (applied.Length > 0 && !applied.Contains("20261225021635_CompactReceptionPaths"))
        {
            throw new InvalidOperationException(
                "Compact reception paths require a fresh database. Existing assessments cannot be migrated."
            );
        }
        await database.Database.MigrateAsync(cancellation.Token);
        await ObserverNodes.BackfillAsync(database, cancellation.Token);
        if (builder.Configuration.GetValue<bool>("RebuildResolvedHops"))
        {
            await ResolvedHopProjection.RebuildAsync(database, cancellation.Token);
        }
        Console.WriteLine("Pulsas database migrations applied.");
    }
    if (builder.Configuration["GeographyCatalogue"] is { } path)
    {
        var manager = new BoundaryImportManager(database, SystemClock.Instance);
        var result = await manager.ApplyAsync(new(path), cancellation.Token);
        var changed = result.Match(
            left: error => throw new InvalidDataException(error.Message),
            right: success => success.ChangedTerritories
        );
        Console.WriteLine($"Changed territories: {changed}.");
    }
    else if (reload)
    {
        throw new InvalidOperationException("ReloadGeography requires GeographyCatalogue.");
    }
    else if (
        builder.Environment.IsDevelopment()
        && builder.Configuration.GetSection("AspireFixture:LithuaniaRegions").Get<string[]>()
            is { Length: > 0 } codes
    )
    {
        var existing = await database
            .Regions.Where(region => codes.Contains(region.Code))
            .Select(region => region.Code)
            .ToListAsync(cancellation.Token);
        foreach (var code in codes.Except(existing, StringComparer.Ordinal))
        {
            database.Regions.Add(
                new StoredRegion
                {
                    Id = Guid.CreateVersion7(),
                    Code = code,
                    CountryCode = "LT",
                }
            );
        }
        await database.SaveChangesAsync(cancellation.Token);
    }
}
