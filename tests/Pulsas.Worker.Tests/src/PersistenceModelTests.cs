using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.MeshCore.Payloads.Control;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using Pulsas.Persistence.Scopes;
using Pulsas.Persistence.Telemetry;
using Xunit;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.Worker.Tests;

// No server is opened: exercise the real configured PostgreSQL provider/model.
public class PersistenceModelTests
{
    [Fact]
    public void Reception_assessment_is_owned_by_reception_and_snapshot_is_not_a_mutable_candidate_join()
    {
        using var db = CreateContext();
        var assessment = db.Model.FindEntityType(typeof(ReceptionPathAssessment))!;
        Assert.Equal(
            nameof(ReceptionPathAssessment.ReceptionId),
            Assert.Single(assessment.FindPrimaryKey()!.Properties).Name
        );
        Assert.Equal(
            ValueGenerated.Never,
            assessment.FindProperty(nameof(ReceptionPathAssessment.ReceptionId))!.ValueGenerated
        );
        Assert.Equal(
            "jsonb",
            assessment.FindProperty(nameof(ReceptionPathAssessment.Result))!.GetColumnType()
        );
        var ownership = Assert.Single(assessment.GetForeignKeys());
        Assert.Equal(typeof(MeshPacketReception), ownership.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, ownership.DeleteBehavior);
        var index = db.Model.FindEntityType(typeof(ResolvedHop))!;
        Assert.Equal(
            ["NodeId", "Position", "ReceptionId"],
            index.GetProperties().Select(p => p.Name).Order()
        );
    }

    [Fact]
    public void Entity_ids_are_required_and_are_not_generated_by_EF()
    {
        using var db = CreateContext();
        var entities = db
            .Model.GetEntityTypes()
            .Where(entity => entity.FindProperty("Id") is not null)
            .ToArray();
        Assert.Equal(28, entities.Length);
        Assert.Single(entities, entity => entity.ClrType == typeof(RouteChangeFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(ResolutionDeclineFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(RoutingLoopFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(PropagationFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(NightGapFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(DistantLinkFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(LinkDeclineFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(ForwardingDeclineFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(RepeaterActivityFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(ObserverReceptionFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(ObserverReportFinding));
        Assert.Single(entities, entity => entity.ClrType == typeof(IdentityGate));
        var hour = Assert.Single(entities, entity => entity.ClrType == typeof(TelemetryHour));
        Assert.Equal(
            DeleteBehavior.Cascade,
            hour.FindProperty(nameof(TelemetryHour.NodeId))!
                .GetContainingForeignKeys()
                .Single()
                .DeleteBehavior
        );
        Assert.Equal(
            DeleteBehavior.SetNull,
            hour.FindProperty(nameof(TelemetryHour.ReporterNodeId))!
                .GetContainingForeignKeys()
                .Single()
                .DeleteBehavior
        );
        var link = Assert.Single(entities, entity => entity.ClrType == typeof(LinkTrafficHour));
        Assert.Equal(4, link.GetForeignKeys().Count());
        Assert.All(link.GetForeignKeys(), key =>
            Assert.Equal(DeleteBehavior.Cascade, key.DeleteBehavior)
        );
        var measurement = Assert.Single(entities, entity =>
            entity.ClrType == typeof(DeviceMeasurement)
        );
        Assert.Equal(3, measurement.GetForeignKeys().Count());
        Assert.All(measurement.GetForeignKeys(), key =>
            Assert.Equal(DeleteBehavior.Restrict, key.DeleteBehavior)
        );
        foreach (var entity in entities)
        {
            Assert.Equal(ValueGenerated.Never, entity.FindProperty("Id")!.ValueGenerated);
            Assert.True(
                entity.ClrType.GetProperty("Id")!.IsDefined(typeof(RequiredMemberAttribute), false)
            );
        }
        var id = GuidV7.Create(new FixedClock());
        var channel = new Channel { Id = id, Name = "Public" };
        db.Channels.Add(channel);
        Assert.Equal(id, channel.Id);
        Assert.False(db.Entry(channel).Property(c => c.Id).IsTemporary);
    }

    [Fact]
    public void EF_does_not_generate_a_fallback_id()
    {
        using var db = CreateContext();
        var channel = new Channel { Id = Guid.Empty, Name = "Public" };
        db.Channels.Add(channel);
        Assert.Equal(Guid.Empty, channel.Id);
    }

    private class FixedClock : IClock
    {
        public Instant GetCurrentInstant() => Instant.FromUtc(2026, 11, 12, 10, 0);
    }

    [Fact]
    public void New_models_do_not_claim_signature_verification_scope_resolution_or_publication()
    {
        var packet = new MeshPacket
        {
            Id = GuidV7.Create(new FixedClock()),
            PacketHash = new byte[32],
            PayloadHash = new byte[32],
            ShortHash = "example1",
            RawPacket = [1, 0, 1],
        };
        Assert.Null(packet.ScopeId);
        Assert.Equal(ScopeResolutionStatus.NotAssessed, packet.ScopeResolutionStatus);
        var channel = new Channel { Id = GuidV7.Create(new FixedClock()), Name = "Public" };
        Assert.False(channel.Active);
        Assert.False(channel.Public);
        Assert.Equal(ChannelKind.Unknown, channel.Kind);
        Assert.Equal(
            MeshNodeSourceType.Unknown,
            new MeshNode
            {
                Id = GuidV7.Create(new FixedClock()),
                PublicKey = new byte[32],
            }.SourceType
        );
    }

    private static TrackingDbContext CreateContext() =>
        new(
            TrackingDatabase
                .Configure(
                    new DbContextOptionsBuilder<TrackingDbContext>(),
                    "Host=127.0.0.1;Port=1;Database=model_only;Username=model_only;Password=unused"
                )
                .Options
        );

    [Fact]
    public void Only_shared_encoded_content_has_a_chat_message_link()
    {
        using var db = CreateContext();
        var link = Assert.Single(
            db.Model.GetEntityTypes().SelectMany(entity => entity.GetForeignKeys()),
            foreignKey => foreignKey.PrincipalEntityType.ClrType == typeof(ChatMessage)
        );
        Assert.Equal(typeof(StoredPacketContent), link.DeclaringEntityType.ClrType);
        Assert.True(link.IsUnique);
        Assert.False(link.IsRequired);
        Assert.Equal(
            nameof(StoredPacketContent.ChatMessageId),
            Assert.Single(link.Properties).Name
        );
    }

    [Fact]
    public void Renamed_payload_facts_dto_preserves_stored_json_shape()
    {
        using var db = CreateContext();
        var property = db
            .Model.FindEntityType(typeof(StoredPacketContent))!
            .FindProperty(nameof(StoredPacketContent.PayloadFacts))!;
        Assert.Equal("json", property.GetColumnType());
        var converter = property.GetTypeMapping().Converter!;
        const string existingJson = """
            {"DestinationHash":null,"SourceHash":null,"ChecksumHex":null,"PublicKey":null,
             "Advert":null,"Trace":null,"Multipart":null,
             "Control":{"SubtypeCode":129,"Subtype":8,"Request":{"Tag":42,"RoleFilter":4,
             "PrefixOnly":true,"Since":null},"Response":null}}
            """;
        var facts = Assert.IsType<PacketPayloadFactsDto>(
            converter.ConvertFromProvider(existingJson)
        );
        Assert.Equal(
            new ControlPayloadFacts(129, ControlSubtype.DiscoveryRequest, new(42, 4, true, null)),
            facts.Control
        );
        using var expected = JsonDocument.Parse(existingJson);
        using var actual = JsonDocument.Parse(
            Assert.IsType<string>(converter.ConvertToProvider(facts))
        );
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    [Fact]
    public void Signature_verification_belongs_to_shared_content_without_an_extra_entity()
    {
        using var db = CreateContext();
        var content = db.Model.FindEntityType(typeof(StoredPacketContent))!;
        var verification = content.FindComplexProperty(
            nameof(StoredPacketContent.SignatureVerification)
        )!;
        Assert.False(verification.IsNullable);
        Assert.Null(db.Model.FindEntityType(typeof(AdvertSignatureVerification)));
        var table = StoreObjectIdentifier.Table("packet_contents", null);
        foreach (
            var (member, column, storeType, nullable) in new[]
            {
                ("Status", "SignatureStatus", "advert_signature_status", false),
                ("FailureReason", "SignatureFailureReason", "advert_signature_error_kind", true),
                ("CheckedAt", "SignatureCheckedAt", "timestamp with time zone", true),
            }
        )
        {
            var property = verification.ComplexType.FindProperty(member)!;
            Assert.Equal(column, property.GetColumnName(table));
            Assert.Equal(storeType, property.GetColumnType());
            Assert.Equal(nullable, property.IsNullable);
            Assert.False(property.IsShadowProperty());
            Assert.Equal(ValueGenerated.Never, property.ValueGenerated);
            Assert.Null(property.GetDefaultValueSql());
        }
        var sql = db.Database.GenerateCreateScript();
        Assert.Contains("\"SignatureStatus\" advert_signature_status NOT NULL", sql);
        Assert.Contains("\"SignatureFailureReason\" advert_signature_error_kind", sql);
        Assert.Contains("\"SignatureCheckedAt\" timestamp with time zone", sql);
        Assert.DoesNotContain("SignatureVerification_", sql);
    }

    [Fact]
    public void Signature_verification_nested_filters_and_projections_translate_to_existing_columns()
    {
        using var db = CreateContext();
        var checkedAt = new FixedClock().GetCurrentInstant();
        var sql = db
            .PacketContents.Where(packet =>
                packet.SignatureVerification.Status == AdvertSignatureStatus.InvalidSignature
                && packet.SignatureVerification.FailureReason
                    == AdvertSignatureErrorKind.SignatureMismatch
                && packet.SignatureVerification.CheckedAt >= checkedAt
            )
            .Select(packet => new
            {
                packet.SignatureVerification.Status,
                packet.SignatureVerification.FailureReason,
                packet.SignatureVerification.CheckedAt,
            })
            .ToQueryString();
        Assert.Contains("\"SignatureStatus\" = 'invalid_signature'", sql);
        Assert.Contains("\"SignatureFailureReason\" = 'signature_mismatch'", sql);
        Assert.Contains("\"SignatureCheckedAt\" >=", sql);
        Assert.DoesNotContain("JOIN", sql);
    }

    [Fact]
    public void Replacing_signature_verification_is_tracked_without_a_separate_entity()
    {
        using var db = CreateContext();
        var packet = new StoredPacketContent
        {
            Id = GuidV7.Create(new FixedClock()),
            PayloadHash = new byte[32],
            Payload = [1],
        };
        db.Attach(packet);
        var original = packet.SignatureVerification;
        var checkedAt = new FixedClock().GetCurrentInstant();
        packet.SignatureVerification = original with
        {
            Status = AdvertSignatureStatus.InvalidSignature,
            FailureReason = AdvertSignatureErrorKind.SignatureMismatch,
            CheckedAt = checkedAt,
        };
        db.ChangeTracker.DetectChanges();
        var entry = db.Entry(packet).ComplexProperty(x => x.SignatureVerification);
        Assert.True(entry.Property(x => x.Status).IsModified);
        Assert.True(entry.Property(x => x.FailureReason).IsModified);
        Assert.True(entry.Property(x => x.CheckedAt).IsModified);
        Assert.Equal(AdvertSignatureStatus.NotChecked, original.Status);
        Assert.Null(original.FailureReason);
        Assert.Null(original.CheckedAt);
        Assert.Single(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Reception_signal_keeps_nullable_columns_and_arrival_indexes()
    {
        using var db = CreateContext();
        var reception = db.Model.FindEntityType(typeof(MeshPacketReception))!;
        var signal = reception.FindComplexProperty(nameof(MeshPacketReception.Signal))!;
        Assert.False(signal.IsNullable);
        Assert.Null(db.Model.FindEntityType(typeof(ReceptionSignal)));
        var table = StoreObjectIdentifier.Table("packet_receptions", null);
        foreach (
            var (member, storeType) in new[] { ("Rssi", "integer"), ("Snr", "double precision") }
        )
        {
            var property = signal.ComplexType.FindProperty(member)!;
            Assert.Equal(member, property.GetColumnName(table));
            Assert.Equal(storeType, property.GetColumnType());
            Assert.True(property.IsNullable);
            Assert.False(property.IsShadowProperty());
        }
        var indexes = reception
            .GetIndexes()
            .Select(index => string.Join(",", index.Properties.Select(p => p.Name)))
            .ToArray();
        Assert.Contains("PacketId,ArrivedAt,Id", indexes);
        Assert.Contains("ObserverId,ArrivedAt,Id", indexes);
        Assert.Contains("ArrivedAt,Id", indexes);
        var identity = reception
            .GetIndexes()
            .Single(index => index.GetDatabaseName() == "ux_receptions_identity");
        Assert.True(identity.IsUnique);
        Assert.Equal("\"ReceptionIdentity\" IS NOT NULL", identity.GetFilter());
        Assert.True(
            reception.FindProperty(nameof(MeshPacketReception.ReceptionIdentity))!.IsNullable
        );
        var timestamp = reception.FindComplexProperty(nameof(MeshPacketReception.ReportTimestamp))!;
        Assert.All(timestamp.ComplexType.GetProperties(), property =>
            Assert.True(property.IsNullable)
        );
        var sql = db.Database.GenerateCreateScript();
        Assert.Contains("\"Rssi\" integer", sql);
        Assert.Contains("\"Snr\" double precision", sql);
        Assert.DoesNotContain("Signal_", sql);
        Assert.Contains("length(\"Code\") > 0", sql);
        Assert.Contains("\"CountryCode\" ~ '^[A-Z]{2}$'", sql);
        Assert.DoesNotContain("^[A-Z]{3,4}$", sql);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Reception_signal_nested_filters_and_projections_translate_to_existing_columns()
    {
        using var db = CreateContext();
        var sql = db
            .MeshPacketReceptions.Where(reception =>
                reception.Signal.Rssi >= -90 && reception.Signal.Snr > 0
            )
            .Select(reception => new { reception.Signal.Rssi, reception.Signal.Snr })
            .ToQueryString();
        Assert.Contains("\"Rssi\" >= -90", sql);
        Assert.Contains("\"Snr\" >", sql);
        Assert.DoesNotContain("JOIN", sql);
    }

    [Fact]
    public void Reception_signal_defaults_to_unknown_and_record_replacement_is_tracked()
    {
        using var db = CreateContext();
        var reception = new MeshPacketReception
        {
            Id = GuidV7.Create(new FixedClock()),
            RegionCode = "VNO",
        };
        Assert.Null(reception.Signal.Rssi);
        Assert.Null(reception.Signal.Snr);
        db.Attach(reception);
        var original = reception.Signal;
        reception.Signal = original with { Rssi = -72, Snr = 4.25 };
        db.ChangeTracker.DetectChanges();
        var entry = db.Entry(reception).ComplexProperty(x => x.Signal);
        Assert.True(entry.Property(x => x.Rssi).IsModified);
        Assert.True(entry.Property(x => x.Snr).IsModified);
        Assert.Null(original.Rssi);
        Assert.Null(original.Snr);
        Assert.Single(db.ChangeTracker.Entries());
        db.ChangeTracker.AcceptAllChanges();
        reception.Signal = new();
        db.ChangeTracker.DetectChanges();
        Assert.True(entry.Property(x => x.Rssi).IsModified);
        Assert.True(entry.Property(x => x.Snr).IsModified);
        Assert.Null(reception.Signal.Rssi);
        Assert.Null(reception.Signal.Snr);
    }

    [Fact]
    public void Configured_provider_generates_all_tables_native_enums_and_spatial_time_mappings()
    {
        using var db = CreateContext();
        var sql = db.Database.GenerateCreateScript();
        Assert.Contains("geometry(Point,4326)", sql);
        Assert.Contains("geometry(MultiPolygon,4326)", sql);
        Assert.Contains("timestamp with time zone", sql);
        Assert.DoesNotContain("candidate_reason[]", sql);
        Assert.DoesNotContain("CREATE TABLE path_steps", sql);
        Assert.DoesNotContain("CREATE TABLE path_segments", sql);
        Assert.Contains("CREATE TABLE packet_scope_candidates", sql);
        Assert.Contains("CREATE TABLE transport_scopes", sql);
        Assert.DoesNotContain("IdentityHash", sql);
        Assert.DoesNotContain("SignatureVerifierRevision", sql);
        Assert.DoesNotContain("\"Key\"", sql);
        Assert.DoesNotContain("scope_key_source", sql);
        Assert.DoesNotContain("\"KeySource\"", sql);
        Assert.DoesNotContain("xmin", sql);
        var shadow = db
            .Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties())
            .Where(p => p.IsShadowProperty())
            .ToArray();
        var version = Assert.Single(shadow);
        Assert.Equal(typeof(StoredPacketContent), version.DeclaringType.ClrType);
        Assert.Equal("Version", version.Name);
        Assert.Equal("xmin", version.GetColumnName());
        Assert.Equal(typeof(uint), version.ClrType);
        Assert.True(version.IsConcurrencyToken);
    }

    [Fact]
    public void Wire_enum_values_roundtrip_through_smallint_including_unnamed_values()
    {
        using var db = CreateContext();
        foreach (
            var (type, name, values) in new[]
            {
                (
                    typeof(MeshPacket),
                    "Type",
                    new object[] { PacketType.Advert, (PacketType)12, (PacketType)14 }
                ),
                (
                    typeof(MeshPacket),
                    "RouteType",
                    new object[] { RouteType.TransportFlood, RouteType.TransportDirect }
                ),
                (
                    typeof(MeshNode),
                    "Role",
                    new object[] { (NodeRole)0, NodeRole.Client, (NodeRole)15 }
                ),
            }
        )
        {
            var property = db.Model.FindEntityType(type)!.FindProperty(name)!;
            Assert.Equal("smallint", property.GetColumnType());
            var converter = property.GetTypeMapping().Converter!;
            foreach (var value in values)
            {
                Assert.IsType<short>(converter.ConvertToProvider(value));
                Assert.Equal(
                    value,
                    converter.ConvertFromProvider(converter.ConvertToProvider(value))
                );
            }
        }
    }

    [Fact]
    public void Transport_scope_coverage_is_an_optional_wgs84_multipolygon()
    {
        using var db = CreateContext();
        var scope = db.Model.FindEntityType(typeof(TransportScope))!;
        var shape = scope.FindProperty(nameof(TransportScope.Shape))!;
        Assert.Equal(typeof(MultiPolygon), shape.ClrType);
        Assert.Equal("geometry(MultiPolygon,4326)", shape.GetColumnType());
        Assert.True(shape.IsNullable);
    }

    [Fact]
    public void Identity_indexes_and_scope_selection_keep_ambiguity_and_private_history_representable()
    {
        using var db = CreateContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        var channel = model.FindEntityType(typeof(Channel))!;
        const string publicIdentity =
            "\"Kind\" = 'standard_public' AND \"Name\" = 'Public' AND \"ConfigurationId\" IS NULL";
        Assert.Contains(
            publicIdentity,
            channel.GetCheckConstraints().Single(c => c.Name == "ck_channel_identity").Sql
        );
        Assert.Contains(publicIdentity, db.Database.GenerateCreateScript());
        Assert.Equal(3, channel.GetIndexes().Count(i => i.IsUnique && i.GetFilter() is not null));
        Assert.All(channel.GetIndexes(), i => Assert.DoesNotContain("Active", i.GetFilter() ?? ""));
        Assert.Equal("C", channel.FindProperty("ConfigurationId")!.GetCollation());
        Assert.Empty(channel.GetDeclaredQueryFilters());
        var candidates = model.FindEntityType(typeof(PacketScopeCandidate))!;
        Assert.Equal(
            new[] { "PacketId", "ScopeId" },
            candidates.FindPrimaryKey()!.Properties.Select(p => p.Name)
        );
        Assert.DoesNotContain(candidates.GetIndexes(), i =>
            i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == "PacketId"
        );
        var packet = model.FindEntityType(typeof(MeshPacket))!;
        Assert.Contains(packet.GetCheckConstraints(), c => c.Name == "ck_packet_scope_selection");
        Assert.Equal(
            DeleteBehavior.Restrict,
            packet
                .GetForeignKeys()
                .Single(f => f.Properties.Any(p => p.Name == "ScopeId"))
                .DeleteBehavior
        );
        Assert.True(packet.FindProperty("TransportCodes")!.IsNullable);
        Assert.Equal("bytea", packet.FindProperty("TransportCodes")!.GetColumnType());
    }
}
