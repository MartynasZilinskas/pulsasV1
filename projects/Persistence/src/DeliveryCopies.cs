using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Pulsas.Persistence;

// Only the fixed production queues created by DurableReportQueues. Never create or migrate them here.
public class DeliveryCopies : DbContext
{
    public static readonly string[] Relations =
    [
        "q_ingestion",
        "a_ingestion",
        "q_ingestion_quarantine",
        "a_ingestion_quarantine",
        "q_packet_content",
        "a_packet_content",
    ];

    public class Copy
    {
        public long MessageId { get; init; }
        public string? Envelope { get; init; }
        public string? Headers { get; init; }
    }

    private DeliveryCopies(DbContextOptions<DeliveryCopies> options)
        : base(options) { }

    public static async Task<DeliveryCopies> AttachAsync(
        TrackingDbContext db,
        CancellationToken cancellationToken
    )
    {
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "Queue cleanup requires an identity transaction."
            );
        var copies = new DeliveryCopies(
            new DbContextOptionsBuilder<DeliveryCopies>()
                .UseNpgsql(db.Database.GetDbConnection())
                .Options
        );
        try
        {
            await copies.Database.UseTransactionAsync(
                transaction.GetDbTransaction(),
                cancellationToken
            );
            return copies;
        }
        catch
        {
            await copies.DisposeAsync();
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        foreach (var name in Relations)
        {
            var row = model.SharedTypeEntity<Copy>(name);
            row.ToTable(name, "pgmq", table => table.ExcludeFromMigrations());
            row.HasKey(r => r.MessageId);
            row.Property(r => r.MessageId).HasColumnName("msg_id").ValueGeneratedNever();
            row.Property(r => r.Envelope).HasColumnName("message").HasColumnType("jsonb");
            row.Property(r => r.Headers).HasColumnName("headers").HasColumnType("jsonb");
        }
    }
}
