using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Geography;
using Pulsas.Persistence;
using Pulsas.Persistence.Regions;
using static Pulsas.PacketProcessing.Contracts.Geography.IBoundaryImportManager;

namespace Pulsas.PacketProcessing.Core.Geography;

public class BoundaryImportManager(TrackingDbContext database, IClock clock)
    : IBoundaryImportManager
{
    public async Task<Either<ImportError, Imported>> ApplyAsync(
        Import import,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        BoundaryCatalogue catalogue;
        try
        {
            catalogue = BoundaryCatalogue.Load(import.CataloguePath);
        }
        catch (Exception ex)
            when (ex
                    is InvalidDataException
                        or JsonException
                        or FileNotFoundException
                        or DirectoryNotFoundException
            )
        {
            return Either<ImportError, Imported>.Left(new($"{import.CataloguePath}: {ex.Message}"));
        }
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var existing = await database.Regions.ToDictionaryAsync(row => row.Code, cancellationToken);
        var omitted = existing
            .Keys.Except(catalogue.Regions.Select(region => region.Code))
            .ToArray();
        if (omitted.Length != 0)
        {
            return Either<ImportError, Imported>.Left(
                new(
                    $"Missing territories: {string.Join(", ", omitted)}. Use geoJsonAreaId: null to remove a boundary."
                )
            );
        }

        var now = clock.GetCurrentInstant();
        var changed = 0;
        foreach (var region in catalogue.Regions)
        {
            if (!existing.TryGetValue(region.Code, out var row))
            {
                row = new StoredRegion
                {
                    Id = Guid.CreateVersion7(),
                    Code = region.Code,
                    CountryCode = region.Country,
                    CreatedAt = now,
                };
                database.Regions.Add(row);
            }
            else if (
                row.Name == region.Name
                && row.CountryCode == region.Country
                && (
                    row.Shape is null
                        ? region.Shape is null
                        : region.Shape is not null && row.Shape.EqualsExact(region.Shape)
                )
            )
            {
                continue;
            }
            row.Name = region.Name;
            row.CountryCode = region.Country;
            row.Shape = region.Shape;
            row.ModifiedAt = now;
            changed++;
        }
        if (changed > 0)
        {
            await database.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new Imported(changed);
    }
}
