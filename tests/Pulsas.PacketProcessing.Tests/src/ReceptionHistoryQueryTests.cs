using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class ReceptionHistoryQueryTests
{
    [Fact]
    public void Digest_alias_encoding_keeps_leading_zeros_and_all_digest_bits()
    {
        var digest = new byte[32];
        digest[31] = 1;
        Assert.Equal(new string('0', 51) + "G", PacketAliasDelivery.Encode(digest));
        digest[0] = 255;
        Assert.Equal("ZW" + new string('0', 49) + "G", PacketAliasDelivery.Encode(digest));
    }

    [Theory]
    [InlineData("ABCDE12345", true, "\"DisplayAlias\" = ")]
    [InlineData("ABC", false, "\"DisplayAlias\" LIKE ")]
    [InlineData("00", false, "\"VerifiedAdvertKey\" LIKE ")]
    [InlineData("00ab", false, "\"VerifiedAdvertKey\" LIKE ")]
    [InlineData("00ABCD", false, "\"VerifiedAdvertKey\" LIKE ")]
    [InlineData("a", false, "\"VerifiedAdvertName\" LIKE ")]
    [InlineData("00ABC", false, "\"VerifiedAdvertName\" LIKE ")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXY_z1234567890-abABC", true, "\"ShortHash\" = ")]
    [InlineData(
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        true,
        "\"VerifiedAdvertKey\" = "
    )]
    [InlineData("Žem%_", false, "\"VerifiedAdvertName\" LIKE ")]
    public void Search_translates_before_the_page_limit(string term, bool exact, string predicate)
    {
        using var db = new TrackingDbContext(
            TrackingDatabase
                .Configure(
                    new DbContextOptionsBuilder<TrackingDbContext>(),
                    "Host=127.0.0.1;Port=1;Database=model_only;Username=model_only;Password=unused"
                )
                .Options
        );
        var page = ReceptionReadManager.SeekReceptions(
            ReceptionReadManager.ApplySearch(db, db.MeshPacketReceptions, new(term)),
            null,
            false,
            false
        );
        var sql = ReceptionReadManager
            .HydrateSearchPage(db.MeshPacketReceptions, page, 4, false)
            .ToQueryString();
        Assert.Contains(predicate, sql);
        Assert.Contains("UNION\n", sql);
        Assert.Contains("LIMIT", sql);
        Assert.Matches("LIMIT @[^\n]+\n\\) AS \\w+\nINNER JOIN packet_receptions", sql);
        Assert.Equal(exact, sql.Contains("NOT EXISTS", StringComparison.Ordinal));
        Assert.Contains("\"Public\" AND", sql);
        Assert.Contains("\"Active\" AND", sql);
        Assert.Contains("\"ClaimedSenderSearchName\" LIKE", sql);
        Assert.Contains("ILIKE", sql);
        Assert.Contains("ESCAPE", sql);
        if (term.Length == 64)
        {
            Assert.Contains("\"PacketHash\" = @digest", sql);
            Assert.Contains("\"SignatureStatus\" = 'verified'", sql);
        }
        else if (predicate.Contains("VerifiedAdvertKey", StringComparison.Ordinal))
        {
            Assert.Contains($"='{term.ToLowerInvariant()}%'", sql);
            Assert.Contains("\"SignatureStatus\" = 'verified'", sql);
        }
        else
        {
            Assert.DoesNotContain("\"VerifiedAdvertKey\" LIKE", sql);
        }
    }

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
