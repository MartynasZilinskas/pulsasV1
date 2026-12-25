using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;
using Npgsql;
using Pulsas.Persistence;
using Xunit;

namespace Pulsas.Worker.Tests;

public class PathAssessmentMigrationTests
{
    [PgmqFact]
    public async Task Additive_assessment_migration_preserves_existing_rows_and_reapplication_is_noop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var admin = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(Environment.GetEnvironmentVariable("PULSAS_PGMQ_TEST_PORT")!),
            Username = "pgmq_test",
            Database = "postgres",
            Pooling = false,
        };
        var name = "path_migration_" + Guid.NewGuid().ToString("N");
        await using var control = new NpgsqlConnection(admin.ConnectionString);
        await control.OpenAsync(token);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", control))
        {
            await create.ExecuteNonQueryAsync(token);
        }
        admin.Database = name;
        try
        {
            await using var db = new TrackingDbContext(
                TrackingDatabase
                    .Configure(
                        new DbContextOptionsBuilder<TrackingDbContext>(),
                        admin.ConnectionString
                    )
                    .Options
            );
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(
                "20261116222318_ReceptionIdentityAndRegionIdentifiers",
                token
            );
            await db.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO regions ("Id", "Code", "CountryCode") VALUES ('00000000-0000-0000-0000-000000000001','TST','LT');
                INSERT INTO observers ("Id", "PublicKey", "ModifiedAt") VALUES ('00000000-0000-0000-0000-000000000002',decode(repeat('01',32),'hex'),'2026-11-01Z');
                INSERT INTO brokers ("Id", "Name", "Endpoint", "ModifiedAt") VALUES ('00000000-0000-0000-0000-000000000003','Synthetic','ws://synthetic.invalid/mqtt','2026-11-01Z');
                INSERT INTO packet_contents ("Id","Type","PayloadVersion","PayloadHash","Payload")
                VALUES ('00000000-0000-0000-0000-000000000005',5,0,decode(repeat('ff',32),'hex'),decode('abcd','hex'));
                INSERT INTO path_steps ("Id","ContentId","Position","Width","Prefix","CandidatesInitialized")
                VALUES ('00000000-0000-0000-0000-000000000006','00000000-0000-0000-0000-000000000005',0,1,decode('00','hex'),false);
                INSERT INTO packets ("Id","ContentId","LastPathStepId","PacketHash","ShortHash","PayloadHash","Type","RouteType",
                    "PathPrefixWidth","RawPacket","ScopeResolutionStatus","SignatureStatus")
                VALUES ('00000000-0000-0000-0000-000000000007','00000000-0000-0000-0000-000000000005',
                    '00000000-0000-0000-0000-000000000006',decode(repeat('03',32),'hex'),'synthetic',decode(repeat('ff',32),'hex'),5,1,1,
                    decode('150100abcd','hex'),'not_assessed','not_checked');
                INSERT INTO path_segments ("Id","PacketId","Position","PathStepId")
                VALUES ('00000000-0000-0000-0000-000000000008','00000000-0000-0000-0000-000000000007',0,'00000000-0000-0000-0000-000000000006');
                INSERT INTO packet_receptions ("Id","ObserverId","BrokerId","RegionCode","ArrivedAt","Association","RawPacket")
                VALUES ('00000000-0000-0000-0000-000000000004','00000000-0000-0000-0000-000000000002',
                    '00000000-0000-0000-0000-000000000003','TST','2026-11-01Z','publisher_asserted_rx',decode('010001','hex'));
                UPDATE packet_receptions SET "PacketId" = '00000000-0000-0000-0000-000000000007';
                """,
                token
            );
            var before = await RowsAsync(db, token);
            await migrator.MigrateAsync("20261201172127_MapOptimisticPacketWrites", token);
            Assert.Equal(before, await RowsAsync(db, token));
            await AssertChatPayloadCutoverAsync(db, token);
            await db.Database.MigrateAsync(token);
            Assert.Empty(await db.ReceptionPathAssessments.ToArrayAsync(token));
            Assert.False(db.Database.HasPendingModelChanges());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", control);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static async Task AssertChatPayloadCutoverAsync(
        TrackingDbContext db,
        CancellationToken token
    )
    {
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO channels ("Id", "Kind", "Name", "Public", "Active")
            VALUES ('10000000-0000-0000-0000-000000000001', 'hashtag', '#migration', false, false);
            INSERT INTO chat_messages ("Id", "ChannelId", "PayloadHash", "ClaimedSenderName", "Text", "SentAt")
            SELECT ('20000000-0000-0000-0000-00000000000' || n)::uuid,
                '10000000-0000-0000-0000-000000000001', decode(repeat('0' || n, 32), 'hex'),
                'claimed', 'legacy text', '2026-11-02Z'
            FROM generate_series(1, 4) n;
            INSERT INTO packet_contents ("Id", "Type", "PayloadVersion", "PayloadHash", "Payload", "ChatMessageId")
            SELECT ('30000000-0000-0000-0000-00000000000' || n)::uuid, 5, 0,
                decode(repeat('0' || n, 32), 'hex'), decode('0' || n, 'hex'),
                ('20000000-0000-0000-0000-00000000000' || message)::uuid
            FROM (VALUES (1, 1), (2, 1), (3, 1), (4, 2), (5, 2), (6, 3)) AS links(n, message);
            INSERT INTO packets ("Id", "ContentId", "PacketHash", "ShortHash", "PayloadHash", "Type", "RouteType",
                "PathPrefixWidth", "RawPacket", "ScopeResolutionStatus")
            SELECT ('40000000-0000-0000-0000-00000000000' || n)::uuid,
                ('30000000-0000-0000-0000-00000000000' || content)::uuid,
                decode(repeat('1' || n, 32), 'hex'), 'fixture0' || n,
                decode(repeat('0' || content, 32), 'hex'), 5, 1, 1, decode('150000', 'hex'), 'not_assessed'
            FROM (VALUES (1, 3), (2, 2)) AS packets(n, content);
            INSERT INTO packet_receptions ("Id", "ObserverId", "BrokerId", "RegionCode", "ArrivedAt", "Association", "PacketId")
            SELECT ('50000000-0000-0000-0000-00000000000' || n)::uuid,
                '00000000-0000-0000-0000-000000000002', '00000000-0000-0000-0000-000000000003',
                'TST', '2026-11-02Z', 'publisher_asserted_rx',
                ('40000000-0000-0000-0000-00000000000' || n)::uuid
            FROM generate_series(1, 2) n;
            """,
            token
        );
        var expected = JsonNode.Parse(await RowsAsync(db, token))!;
        foreach (var reception in expected["receptions"]!.AsArray())
        {
            reception!["AdvertRejectionProcessed"] = false;
            reception["TrafficCompacted"] = false;
            reception["FirstHopInvalidated"] = false;
            reception["Suppressed"] = false;
        }
        foreach (var row in expected["contents"]!.AsArray().Concat(expected["packets"]!.AsArray()))
        {
            row!["RetentionDeferred"] = false;
        }
        foreach (var observer in expected["observers"]!.AsArray())
        {
            observer!["LastStatusAt"] = null;
            observer["OnlineSince"] = null;
            observer["StatusRegionCode"] = null;
            observer["ClientVersion"] = null;
            observer["DeviceUptimeSeconds"] = null;
        }
        // This historical comparison reads the path tables retired by CompactReceptionPaths.
        const string beforeCompactPaths = "20261225000236_HourlyQualityDetail";
        await db.Database.MigrateAsync(beforeCompactPaths, token);
        var migrated = await RowsAsync(db, token);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(migrated)));
        Assert.False(await db.PacketContents.AnyAsync(c => c.DisplayAlias != null, token));
        Assert.False(await db.MeshPackets.AnyAsync(p => p.TraceProgressLength != null, token));

        var links = await db
            .PacketContents.AsNoTracking()
            .Where(content => content.ChatMessageId != null)
            .Select(content => new { content.Id, Message = content.ChatMessage! })
            .OrderBy(row => row.Id)
            .ToArrayAsync(token);
        Assert.Equal(6, links.Select(row => row.Message.Id).Distinct().Count());
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000001"), links[2].Message.Id);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000002"), links[3].Message.Id);
        Assert.Equal(Guid.Parse("20000000-0000-0000-0000-000000000003"), links[5].Message.Id);
        Assert.True(
            await db.ChatMessages.AnyAsync(
                message => message.Id == Guid.Parse("20000000-0000-0000-0000-000000000004"),
                token
            )
        );
        Assert.All(links, row =>
        {
            Assert.Equal(Guid.Parse("10000000-0000-0000-0000-000000000001"), row.Message.ChannelId);
            Assert.Equal("legacy text", row.Message.Text);
            Assert.Equal("claimed", row.Message.ClaimedSenderName);
            Assert.Equal(Instant.FromUtc(2026, 11, 2, 0, 0), row.Message.SentAt);
        });
        await db.Database.MigrateAsync(beforeCompactPaths, token);
        Assert.Equal(migrated, await RowsAsync(db, token));
        Assert.Equal(7, await db.ChatMessages.CountAsync(token));
    }

    private static Task<string> RowsAsync(TrackingDbContext db, CancellationToken token) =>
        db
            .Database.SqlQueryRaw<string>(
                """
                -- Compare fields retained by both the assessment and packet-content cutovers.
                SELECT jsonb_build_object(
                    'receptions',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id") FROM packet_receptions r),
                    'observers',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id") FROM observers r),
                    'brokers',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id") FROM brokers r),
                    'regions',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id") FROM regions r),
                    'contents',(SELECT jsonb_agg(to_jsonb(r) - ARRAY[
                        'DisplayAlias','VerifiedAdvertKey','VerifiedAdvertName',
                        'AdvertRejection','ChatMessageId','GroupTextNoMatchRevision','PayloadFacts',
                        'SignatureCheckedAt','SignatureFailureReason','SignatureStatus'] ORDER BY r."Id") FROM packet_contents r),
                    'packets',(SELECT jsonb_agg(to_jsonb(r) - ARRAY[
                        'DisplayAlias','TraceProgressLength',
                        'ChatMessageId','DecodedPayload','DecoderRevision','PathPrefixes',
                        'SignatureCheckedAt','SignatureFailureReason','SignatureStatus'] ORDER BY r."Id") FROM packets r),
                    'hops',(SELECT jsonb_agg(to_jsonb(r) ORDER BY r."Id") FROM path_segments r),
                    'steps',(SELECT jsonb_agg(to_jsonb(r) - 'CandidateCatalogueFingerprint' - 'CandidateNodeIds' ORDER BY r."Id") FROM path_steps r))::text AS "Value"
                """
            )
            .SingleAsync(token);
}
