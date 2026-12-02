using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NetTopologySuite.Geometries;
using Npgsql;
using Pulsas.Persistence;
using Pulsas.Persistence.Regions;
using Xunit;

namespace Pulsas.Worker.Tests;

public class GeographyDatabase : IAsyncLifetime
{
    private readonly string databaseName = $"geography_test_{Guid.NewGuid():N}";
    private string? adminConnectionString;
    private string? connectionString;

    public async Task InitializeAsync()
    {
        var configuredPort = Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT");
        if (configuredPort is null)
        {
            return; // All tests in this collection are opt-in.
        }
        if (!int.TryParse(configuredPort, out var port) || port is < 1 or > 65535)
        {
            throw new InvalidOperationException("PULSAS_PGMQ_TEST_PORT must be a valid TCP port.");
        }

        var admin = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Username = "pgmq_test",
            Database = "postgres",
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 30,
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var cancellationToken = timeout.Token;
        await using (var connection = new NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var create = new NpgsqlCommand(
                $"CREATE DATABASE {databaseName}",
                connection
            );
            await create.ExecuteNonQueryAsync(cancellationToken);
            adminConnectionString = admin.ConnectionString;
        }

        admin.Database = databaseName;
        connectionString = admin.ConnectionString;
        try
        {
            await using var database = CreateDbContext();
            await database.Database.MigrateAsync(cancellationToken);
            database.Regions.AddRange(
                Region("KUN", 23.5, 54.6, 23.8, 54.9),
                Region("PLQ", 21.5, 55.6, 21.8, 55.9),
                Region("SQQ", 24.2, 55.8, 24.5, 56.0),
                Region("VNO", 25.3, 54.9, 25.6, 55.2)
            );
            await database.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public TrackingDbContext CreateDbContext(SaveChangesInterceptor? interceptor = null)
    {
        var options = TrackingDatabase.Configure(
            new DbContextOptionsBuilder<TrackingDbContext>(),
            connectionString ?? throw new InvalidOperationException("No test database was created.")
        );
        if (interceptor is not null)
        {
            options.AddInterceptors(interceptor);
        }
        return new(options.Options);
    }

    public async Task DisposeAsync()
    {
        if (adminConnectionString is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync(timeout.Token);
        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE {databaseName} WITH (FORCE)",
            connection
        );
        await drop.ExecuteNonQueryAsync(timeout.Token);
        connectionString = null;
        adminConnectionString = null;
    }

    // Test rectangles cover the generator's sample coordinates, not administrative borders.
    private static StoredRegion Region(
        string code,
        double west,
        double south,
        double east,
        double north
    )
    {
        var rectangle = new GeometryFactory(new PrecisionModel(), 4326);
        return new()
        {
            Id = Guid.NewGuid(),
            Code = code,
            CountryCode = "LT",
            Shape = rectangle.CreateMultiPolygon([
                (Polygon)rectangle.ToGeometry(new Envelope(west, east, south, north)),
            ]),
        };
    }
}
