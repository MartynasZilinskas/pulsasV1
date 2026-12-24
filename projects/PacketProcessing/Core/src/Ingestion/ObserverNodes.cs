using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.Persistence;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public static class ObserverNodes
{
    internal static async Task<Guid> AddObserverAsync(
        TrackingDbContext database,
        StoredObserver observer,
        IClock clock,
        CancellationToken cancellationToken
    )
    {
        database.Observers.Add(observer);
        return await EnsureIdentityAsync(database, observer, clock, cancellationToken);
    }

    internal static async Task<Guid> EnsureIdentityAsync(
        TrackingDbContext database,
        StoredObserver observer,
        IClock clock,
        CancellationToken cancellationToken
    )
    {
        var existing = await database
            .MeshNodes.Where(n => n.PublicKey == observer.PublicKey)
            .Select(n => (Guid?)n.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is { } id)
        {
            return id;
        }
        var node = Identity(observer.PublicKey, observer.CreatedAt, clock);
        database.MeshNodes.Add(node);
        return node.Id;
    }

    public static async Task BackfillAsync(
        TrackingDbContext database,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            await using var tx = await database.Database.BeginTransactionAsync(cancellationToken);
            await IdentityGate.AcquireAsync(database, false, cancellationToken);
            var missing = await database
                .Observers.Where(o => !database.MeshNodes.Any(n => n.PublicKey == o.PublicKey))
                .Where(o =>
                    !database.IdentityPolicies.Any(p => p.Blocked && p.PublicKey == o.PublicKey)
                )
                .OrderBy(o => o.Id)
                .Select(o => new { o.PublicKey, o.CreatedAt })
                .Take(500)
                .ToArrayAsync(cancellationToken);
            if (missing.Length == 0)
            {
                return;
            }

            database.MeshNodes.AddRange(
                missing.Select(o => Identity(o.PublicKey, o.CreatedAt, SystemClock.Instance))
            );
            try
            {
                await database.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException exception)
                when (PostgresWriteErrors.NodeKeyConflict(exception))
            {
                // A concurrent insert changed the missing set. Re-read the rolled-back batch.
                continue;
            }
            finally
            {
                database.ChangeTracker.Clear();
            }
        }
    }

    private static MeshNode Identity(byte[] key, Instant? createdAt, IClock clock) =>
        new()
        {
            Id = GuidV7.Create(clock),
            PublicKey = key,
            CreatedAt = createdAt,
            SourceType = MeshNodeSourceType.MqttBroker,
        };
}
