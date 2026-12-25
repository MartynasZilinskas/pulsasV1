using System.Buffers.Binary;
using System.Data;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace Pulsas.Persistence;

// Absence means normal participation. A block can outlive both registry rows.
public class IdentityPolicy
{
    public required byte[] PublicKey { get; init; }
    public bool Excluded { get; set; }
    public bool Blocked { get; set; }

    [DbFunction("substr", IsBuiltIn = true)]
    public static byte[] Slice(byte[] payload, int start, int count) =>
        throw new NotSupportedException();
}

// A constant query source exists even before the first identity is discovered.
public class IdentityGate
{
    public required int Id { get; init; }
    public long TopologyRevision { get; set; }

    public static Task<int> InvalidateTopologyAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    ) =>
        db.Set<IdentityGate>()
            .Where(g => g.Id == 1)
            .ExecuteUpdateAsync(
                set => set.SetProperty(g => g.TopologyRevision, g => g.TopologyRevision + 1),
                cancellationToken
            );

    public static async Task AcquireAsync(
        TrackingDbContext db,
        bool exclusive,
        CancellationToken cancellationToken
    )
    {
        if (
            db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel
            != IsolationLevel.ReadCommitted
        )
        {
            throw new InvalidOperationException(
                "Identity coordination needs a read-committed transaction."
            );
        }
        // Policy reads must be a separate statement after the wait. Ordinary deliveries share this lock.
        var source = db.Set<IdentityGate>().Where(g => g.Id == 1);
        var query = exclusive
            ? source.Select(g => Write(0x50554c53, g.Id))
            : source.Select(g => Read(0x50554c53, g.Id));
        _ = await query.SingleAsync(cancellationToken);
    }

    // Take after the shared identity gate. Only competing checks need to wait:
    // their new occurrence IDs can order the same observer keys differently.
    public static async Task CoordinateObserverReportsAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    )
    {
        if (db.Database.CurrentTransaction == null)
        {
            throw new InvalidOperationException(
                "Observer report coordination requires a transaction."
            );
        }
        _ = await db.Set<IdentityGate>()
            .Where(g => g.Id == 1)
            .Select(g => Write(0x4F425352, g.Id))
            .SingleAsync(cancellationToken);
    }

    // Always after the shared identity gate. Concurrent deliveries still share the target;
    // only maintenance needs a stable set of samples for this particular device.
    public static async Task CoordinateTelemetryAsync(
        TrackingDbContext db,
        Guid nodeId,
        bool maintenance,
        CancellationToken cancellationToken
    )
    {
        if (db.Database.CurrentTransaction == null)
        {
            throw new InvalidOperationException("Telemetry coordination requires a transaction.");
        }
        var key = BinaryPrimitives.ReadInt32LittleEndian(nodeId.ToByteArray().AsSpan(12));
        var source = db.Set<IdentityGate>().Where(g => g.Id == 1);
        var query = maintenance
            ? source.Select(g => Write(0x54454c45, key))
            : source.Select(g => Read(0x54454c45, key));
        _ = await query.SingleAsync(cancellationToken);
    }

    private static string Read(int domain, int id) => throw new NotSupportedException();

    private static string Write(int domain, int id) => throw new NotSupportedException();

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<IdentityGate>().ToTable("identity_gate").HasData(new IdentityGate { Id = 1 });
        model.Entity<IdentityGate>().Property(g => g.Id).ValueGeneratedNever();
        model.Entity<IdentityPolicy>().ToTable("identity_policies").HasKey(p => p.PublicKey);
        model.HasDbFunction(() => IdentityPolicy.Slice(null!, default, default));
        var text = new StringTypeMapping("text", DbType.String);
        Map(() => Read(default, default), "pg_advisory_xact_lock_shared");
        Map(() => Write(default, default), "pg_advisory_xact_lock");
        void Map(Expression<Func<string>> method, string name) =>
            model
                .HasDbFunction(method)
                .HasTranslation(args => new SqlUnaryExpression(
                    ExpressionType.Convert,
                    new SqlFunctionExpression(
                        name,
                        args,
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
