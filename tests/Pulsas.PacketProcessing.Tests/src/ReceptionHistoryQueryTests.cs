using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class ReceptionHistoryQueryTests
{
    [Theory]
    [InlineData(false, false, "<", " DESC")]
    [InlineData(false, true, "<=", " DESC")]
    [InlineData(true, false, ">", "")]
    [InlineData(true, true, ">=", "")]
    public void Npgsql_translates_reception_seek_to_ordered_tuple_comparison(
        bool newer,
        bool inclusive,
        string comparison,
        string order
    )
    {
        using var db = new TrackingDbContext(
            TrackingDatabase
                .Configure(
                    new DbContextOptionsBuilder<TrackingDbContext>(),
                    "Host=127.0.0.1;Port=1;Database=model_only;Username=model_only;Password=unused"
                )
                .Options
        );
        var sql = ReceptionReadManager
            .SeekReceptions(
                db.MeshPacketReceptions,
                new(Instant.FromUnixTimeSeconds(12345), Guid.Empty),
                newer,
                inclusive
            )
            .Take(33)
            .Select(ReceptionReadManager.Reception)
            .ToQueryString();
        Assert.Matches($"""WHERE \(\w+\."ArrivedAt", \w+\."Id"\) {comparison} \(""", sql);
        Assert.Matches($"""ORDER BY \w+\."ArrivedAt"{order}, \w+\."Id"{order}""", sql);
        Assert.Contains("LIMIT", sql);
        Assert.DoesNotContain("OFFSET", sql);
    }
}
