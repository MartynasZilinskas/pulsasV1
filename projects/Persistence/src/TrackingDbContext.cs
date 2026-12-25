using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.Persistence.Analytics;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Paths;
using Pulsas.Persistence.Receptions;
using Pulsas.Persistence.Regions;
using Pulsas.Persistence.Scopes;
using Pulsas.Persistence.Telemetry;

namespace Pulsas.Persistence;

public class TrackingDbContext(
    DbContextOptions<TrackingDbContext> options,
    PacketHistory? history = null
) : DbContext(options)
{
    private readonly Instant? historyStart = history?.Cutoff;

    // Captured when the context is created so every read in a transaction uses
    // the same retained-detail boundary.
    public Instant? HistoryStart => historyStart;

    public DbSet<IdentityPolicy> IdentityPolicies => Set<IdentityPolicy>();
    public IQueryable<MeshNode> RestrictedNodes =>
        MeshNodes.Where(n => IdentityPolicies.Any(p => p.PublicKey == n.PublicKey));

    // The full signed key occupies the first 32 bytes, even before search projections are backfilled.
    public IQueryable<StoredPacketContent> VerifiedAdverts =>
        PacketContents.Where(c =>
            c.Type == PacketType.Advert
            && c.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
            && c.SignatureVerification.Status == Packets.AdvertSignatureStatus.Verified
        );
    public IQueryable<MeshPacketReception> EligibleReceptions =>
        RetainedReceptions.Where(r =>
            !r.Suppressed
            && !IdentityPolicies.Any(p => p.PublicKey == r.Observer.PublicKey)
            && !VerifiedAdverts.Any(c =>
                c.Id == r.Packet!.ContentId
                && IdentityPolicies.Any(p => p.PublicKey == IdentityPolicy.Slice(c.Payload, 1, 32))
            )
        );
    public IQueryable<MeshPacketReception> RetainedReceptions =>
        historyStart is { } cutoff
            ? MeshPacketReceptions.Where(r => r.ArrivedAt >= cutoff)
            : MeshPacketReceptions;
    public DbSet<MeshPacket> MeshPackets => Set<MeshPacket>();
    public DbSet<StoredPacketContent> PacketContents => Set<StoredPacketContent>();
    public DbSet<PacketContentTag> PacketContentTags => Set<PacketContentTag>();
    public DbSet<ReceptionPathAssessment> ReceptionPathAssessments =>
        Set<ReceptionPathAssessment>();
    public DbSet<ResolvedHop> ResolvedHops => Set<ResolvedHop>();
    public DbSet<Chat.Channel> Channels => Set<Chat.Channel>();
    public DbSet<Chat.ChatMessage> ChatMessages => Set<Chat.ChatMessage>();
    public DbSet<MeshPacketReception> MeshPacketReceptions => Set<MeshPacketReception>();
    public DbSet<MeshNode> MeshNodes => Set<MeshNode>();
    public DbSet<MeshNodeRegionHearing> MeshNodeRegionHearings => Set<MeshNodeRegionHearing>();
    public DbSet<StoredNeighbourObservation> NeighbourObservations =>
        Set<StoredNeighbourObservation>();
    public DbSet<StoredObserver> Observers => Set<StoredObserver>();
    public DbSet<ObserverReportFinding> ObserverReportFindings => Set<ObserverReportFinding>();
    public DbSet<LinkDeclineFinding> LinkDeclineFindings => Set<LinkDeclineFinding>();
    public DbSet<DistantLinkFinding> DistantLinkFindings => Set<DistantLinkFinding>();
    public DbSet<NightGapFinding> NightGapFindings => Set<NightGapFinding>();
    public DbSet<RoutingLoopFinding> RoutingLoopFindings => Set<RoutingLoopFinding>();
    public DbSet<RouteChangeFinding> RouteChangeFindings => Set<RouteChangeFinding>();
    public DbSet<ResolutionDeclineFinding> ResolutionDeclineFindings =>
        Set<ResolutionDeclineFinding>();
    public DbSet<RoutingLoopHour> RoutingLoopHours => Set<RoutingLoopHour>();
    public DbSet<PropagationFinding> PropagationFindings => Set<PropagationFinding>();
    public DbSet<PropagationMember> PropagationMembers => Set<PropagationMember>();
    public DbSet<ForwardingDeclineFinding> ForwardingDeclineFindings =>
        Set<ForwardingDeclineFinding>();
    public DbSet<RepeaterActivityFinding> RepeaterActivityFindings =>
        Set<RepeaterActivityFinding>();
    public DbSet<ObserverReceptionFinding> ObserverReceptionFindings =>
        Set<ObserverReceptionFinding>();
    public DbSet<DeviceMeasurement> DeviceMeasurements => Set<DeviceMeasurement>();
    public DbSet<TelemetryHour> TelemetryHours => Set<TelemetryHour>();
    public DbSet<TelemetryBoundary> TelemetryBoundaries => Set<TelemetryBoundary>();
    public DbSet<RemovedSensorAdvert> RemovedSensorAdverts => Set<RemovedSensorAdvert>();
    public IQueryable<TelemetryHour> EligibleTelemetryHours =>
        TelemetryHours.Where(h =>
            !RestrictedNodes.Any(n => n.Id == h.NodeId || n.Id == h.ReporterNodeId)
            && !DeviceMeasurements.Any(m =>
                m.NodeId == h.NodeId
                && !m.Compacted
                && m.SampledAt < h.Start + Duration.FromHours(1)
                && !TelemetryBoundaries.Any(b =>
                    b.NodeId == m.NodeId && m.SampledAt < b.PrunedBefore
                )
            )
        );
    public DbSet<TrafficHour> TrafficHours => Set<TrafficHour>();
    public DbSet<TrafficPruningHour> TrafficPruningHours => Set<TrafficPruningHour>();
    public DbSet<ObserverTrafficHour> ObserverTrafficHours => Set<ObserverTrafficHour>();
    public DbSet<RelayTrafficHour> RelayTrafficHours => Set<RelayTrafficHour>();
    public DbSet<LinkTrafficHour> LinkTrafficHours => Set<LinkTrafficHour>();
    public DbSet<StoredBroker> Brokers => Set<StoredBroker>();
    public DbSet<StoredRegion> Regions => Set<StoredRegion>();
    public DbSet<StoredReceptionTypeCount> ReceptionTypeCounts => Set<StoredReceptionTypeCount>();
    public DbSet<StoredDailyReceptionTypeCount> DailyReceptionTypeCounts =>
        Set<StoredDailyReceptionTypeCount>();
    public DbSet<TransportScope> TransportScopes => Set<TransportScope>();
    public DbSet<PacketScopeCandidate> PacketScopeCandidates => Set<PacketScopeCandidate>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        LiveNotifications.Configure(model);
        ChatContentLock.Configure(model);
        IdentityGate.Configure(model);
        model.HasDbFunction(() => ArrivalBuckets.Bin(default, default, NodaConstants.UnixEpoch));
        model
            .HasDbFunction(() => AssessmentSnapshotText.FromJsonb(string.Empty))
            .HasParameter("jsonb")
            .HasStoreType("jsonb");
        model.HasDbFunction(() => AssessmentSnapshotText.ByteLength(string.Empty));
        var assessment = model.Entity<ReceptionPathAssessment>();
        assessment.ToTable("reception_path_assessments");
        assessment.HasKey(row => row.ReceptionId);
        assessment.Property(row => row.ReceptionId).ValueGeneratedNever();
        assessment.Property(row => row.Result).HasColumnType("jsonb");
        assessment
            .HasOne(row => row.Reception)
            .WithMany()
            .HasForeignKey(row => row.ReceptionId)
            .OnDelete(DeleteBehavior.Restrict);
        var resolved = model.Entity<ResolvedHop>();
        resolved.ToTable("resolved_hops");
        resolved.HasKey(row => new { row.ReceptionId, row.Position });
        resolved.HasIndex(row => new
        {
            row.NodeId,
            row.ReceptionId,
            row.Position,
        });
        resolved
            .HasOne<ReceptionPathAssessment>()
            .WithMany()
            .HasForeignKey(row => row.ReceptionId)
            .OnDelete(DeleteBehavior.Cascade);
        resolved
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(row => row.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var packet = model.Entity<MeshPacket>();
        packet.HasIndex(p => new { p.RetentionDeferred, p.Id });
        packet.ToTable("packets", table =>
        {
            table.HasCheckConstraint(
                "ck_packet_hash_lengths",
                "octet_length(\"PacketHash\") = 32 AND octet_length(\"PayloadHash\") = 32"
            );
            table.HasCheckConstraint(
                "ck_packet_transport_codes",
                "\"TransportCodes\" IS NULL OR octet_length(\"TransportCodes\") = 4"
            );
            table.HasCheckConstraint(
                "ck_packet_path_prefix_width",
                "\"PathPrefixWidth\" BETWEEN 1 AND 4"
            );
            table.HasCheckConstraint("ck_packet_type", "\"Type\" BETWEEN 0 AND 15");
            table.HasCheckConstraint("ck_packet_route_type", "\"RouteType\" BETWEEN 0 AND 3");
            table.HasCheckConstraint(
                "ck_packet_short_hash",
                "\"ShortHash\" ~ '^[A-Za-z0-9_-]{8,43}$'"
            );
            table.HasCheckConstraint(
                "ck_packet_display_alias",
                "\"DisplayAlias\" ~ '^[0-9A-HJKMNP-TV-Z]{10,52}$'"
            );
            table.HasCheckConstraint(
                "ck_packet_scope_selection",
                "(\"ScopeResolutionStatus\" = 'matched') = (\"ScopeId\" IS NOT NULL)"
            );
        });
        packet.HasKey(x => x.Id);
        packet.Property(x => x.Id).ValueGeneratedNever();
        packet
            .HasOne(x => x.Content)
            .WithMany()
            .HasForeignKey(x => x.ContentId)
            .OnDelete(DeleteBehavior.Restrict);
        packet.HasIndex(x => x.PacketHash).IsUnique().HasDatabaseName("ux_packets_hash");
        packet.Property(x => x.ShortHash).HasMaxLength(43).UseCollation("C");
        packet.HasIndex(x => x.ShortHash).IsUnique().HasDatabaseName("ux_packets_short_hash");
        packet.Property(x => x.DisplayAlias).HasMaxLength(52).UseCollation("C");
        packet
            .HasIndex(x => x.DisplayAlias)
            .IsUnique()
            .HasFilter("\"DisplayAlias\" IS NOT NULL")
            .HasDatabaseName("ux_packets_display_alias");
        packet.Property(x => x.Type).HasConversion<short>().HasColumnType("smallint");
        packet.Property(x => x.RouteType).HasConversion<short>().HasColumnType("smallint");
        var content = model.Entity<StoredPacketContent>();
        content.HasIndex(c => new { c.RetentionDeferred, c.Id });
        content.ComplexProperty(
            x => x.SignatureVerification,
            verification =>
            {
                verification.IsRequired();
                verification
                    .Property(x => x.Status)
                    .HasColumnName("SignatureStatus")
                    .HasColumnType("advert_signature_status");
                verification
                    .Property(x => x.FailureReason)
                    .HasColumnName("SignatureFailureReason")
                    .HasColumnType("advert_signature_error_kind");
                verification
                    .Property(x => x.CheckedAt)
                    .HasColumnName("SignatureCheckedAt")
                    .HasColumnType("timestamp with time zone");
            }
        );
        packet.Property(x => x.ScopeResolutionStatus).HasColumnType("scope_resolution_status");
        packet.HasIndex(x => new { x.Type, x.PayloadHash });
        packet
            .HasOne(x => x.Scope)
            .WithMany()
            .HasForeignKey(x => x.ScopeId)
            .OnDelete(DeleteBehavior.Restrict);

        content.ToTable("packet_contents", table =>
        {
            table.HasCheckConstraint("ck_content_hash", "octet_length(\"PayloadHash\") = 32");
            table.HasCheckConstraint(
                "ck_content_type_version",
                "\"Type\" BETWEEN 0 AND 15 AND \"PayloadVersion\" BETWEEN 0 AND 3"
            );
        });
        content.HasKey(x => x.Id);
        content.Property(x => x.DisplayAlias).HasMaxLength(54).UseCollation("C");
        content
            .HasIndex(x => x.DisplayAlias)
            .IsUnique()
            .HasDatabaseName("ux_packet_contents_display_alias");
        content.Property<uint>("Version").IsRowVersion();
        content.Property(x => x.Id).ValueGeneratedNever();
        content.Property(x => x.Type).HasConversion<short>().HasColumnType("smallint");
        content.Property(x => x.VerifiedAdvertKey).HasMaxLength(64).UseCollation("C");
        content.Property(x => x.VerifiedAdvertName).UseCollation("C");
        content.HasIndex(x => x.VerifiedAdvertKey).HasFilter("\"VerifiedAdvertKey\" IS NOT NULL");
        content.HasIndex(x => x.VerifiedAdvertName).HasFilter("\"VerifiedAdvertName\" IS NOT NULL");
        content
            .Property(x => x.PayloadFacts)
            .HasConversion(
                facts => JsonSerializer.Serialize(facts, (JsonSerializerOptions?)null),
                json =>
                    JsonSerializer.Deserialize<PacketPayloadFactsDto>(
                        json,
                        (JsonSerializerOptions?)null
                    )
            )
            // json preserves escaped NUL in advertised names; jsonb rejects it.
            .HasColumnType("json");
        content
            .HasOne(x => x.ChatMessage)
            .WithOne()
            .HasForeignKey<StoredPacketContent>(x => x.ChatMessageId)
            .OnDelete(DeleteBehavior.Restrict);
        content
            .HasIndex(x => new
            {
                x.Type,
                x.PayloadVersion,
                x.PayloadHash,
            })
            .IsUnique();
        content
            .HasMany(x => x.Tags)
            .WithOne()
            .HasForeignKey(x => x.ContentId)
            .OnDelete(DeleteBehavior.Cascade);
        var tag = model.Entity<PacketContentTag>();
        tag.ToTable("packet_content_tags", table =>
            table.HasCheckConstraint("ck_content_tag", "\"Tag\" ~ '^[a-z0-9][a-z0-9-]{0,63}$'")
        );
        tag.HasKey(x => new { x.ContentId, x.Tag });
        tag.Property(x => x.Tag).HasMaxLength(64).UseCollation("C");
        tag.HasIndex(x => new { x.Tag, x.ContentId });

        var channel = model.Entity<Chat.Channel>();
        channel.ToTable("channels", table =>
        {
            table.HasCheckConstraint(
                "ck_channel_identity",
                "(\"Kind\" = 'standard_public' AND \"Name\" = 'Public' AND \"ConfigurationId\" IS NULL) OR (\"Kind\" = 'hashtag' AND \"ConfigurationId\" IS NULL AND left(\"Name\", 1) = '#' AND length(\"Name\") > 1) OR (\"Kind\" = 'explicit_key' AND \"ConfigurationId\" IS NOT NULL AND length(btrim(\"ConfigurationId\")) > 0)"
            );
            table.HasCheckConstraint("ck_channel_name", "length(btrim(\"Name\")) > 0");
        });
        channel.HasKey(x => x.Id);
        channel.Property(x => x.Id).ValueGeneratedNever();
        channel.Property(x => x.Kind).HasColumnType("channel_kind");
        channel.Property(x => x.Name).UseCollation("C");
        channel.Property(x => x.ConfigurationId).UseCollation("C");
        channel.HasIndex(x => x.Kind).IsUnique().HasFilter("\"Kind\" = 'standard_public'");
        channel.HasIndex(x => x.Name).IsUnique().HasFilter("\"Kind\" = 'hashtag'");
        channel.HasIndex(x => x.ConfigurationId).IsUnique().HasFilter("\"Kind\" = 'explicit_key'");
        var message = model.Entity<Chat.ChatMessage>();
        message.ToTable("chat_messages");
        message.HasKey(x => x.Id);
        message.Property(x => x.Id).ValueGeneratedNever();
        message.Property(x => x.ClaimedSenderSearchName).UseCollation("C");
        message
            .HasOne(x => x.Channel)
            .WithMany()
            .HasForeignKey(x => x.ChannelId)
            .OnDelete(DeleteBehavior.Restrict);

        var reception = model.Entity<MeshPacketReception>();
        reception.ToTable("packet_receptions", table =>
        {
            table.HasCheckConstraint("ck_reception_region_code", "length(\"RegionCode\") > 0");
            table.HasCheckConstraint(
                "ck_reception_identity",
                "octet_length(\"ReceptionIdentity\") = 32"
            );
        });
        reception.HasKey(x => x.Id);
        reception.Property(x => x.Id).ValueGeneratedNever();
        reception.Property(x => x.Association).HasColumnType("packet_association");
        reception.ComplexProperty(
            x => x.ReportTimestamp,
            timestamp =>
            {
                timestamp.IsRequired();
                timestamp.Property(x => x.Status).HasColumnName("ReportTimestampStatus");
                timestamp.Property(x => x.Claim).HasColumnName("ReportTimestampClaim");
            }
        );
        reception
            .HasIndex(x => x.ReceptionIdentity)
            .IsUnique()
            .HasFilter("\"ReceptionIdentity\" IS NOT NULL")
            .HasDatabaseName("ux_receptions_identity");
        reception.ComplexProperty(
            x => x.Signal,
            signal =>
            {
                signal.IsRequired();
                signal.Property(x => x.Rssi).HasColumnName("Rssi");
                signal.Property(x => x.Snr).HasColumnName("Snr");
            }
        );
        reception
            .HasOne(x => x.Packet)
            .WithMany()
            .HasForeignKey(x => x.PacketId)
            .OnDelete(DeleteBehavior.Restrict);
        reception
            .HasOne(x => x.Observer)
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Restrict);
        reception
            .HasOne(x => x.Broker)
            .WithMany()
            .HasForeignKey(x => x.BrokerId)
            .OnDelete(DeleteBehavior.Restrict);
        reception
            .HasOne(x => x.Region)
            .WithMany()
            .HasForeignKey(x => x.RegionCode)
            .HasPrincipalKey(x => x.Code)
            .OnDelete(DeleteBehavior.Restrict);
        reception.HasIndex(x => new
        {
            x.PacketId,
            x.ArrivedAt,
            x.Id,
        });
        reception.HasIndex(x => new
        {
            x.ObserverId,
            x.ArrivedAt,
            x.Id,
        });
        reception.HasIndex(x => new { x.ArrivedAt, x.Id });
        reception.HasIndex(x => new { x.TrafficCompacted, x.ArrivedAt });

        model.Entity<TrafficPruningHour>().ToTable("traffic_pruning_hours").HasKey(h => h.Start);
        var hour = model.Entity<TrafficHour>();
        hour.ToTable("traffic_hours");
        hour.HasKey(x => x.Start);
        hour.Property(x => x.Totals).HasColumnType("jsonb");
        var observerHour = model.Entity<ObserverTrafficHour>();
        observerHour.ToTable("observer_traffic_hours");
        observerHour.HasKey(x => new { x.Start, x.ObserverId });
        observerHour.Property(x => x.Totals).HasColumnType("jsonb");
        observerHour.Property(x => x.QualityDetail).HasColumnType("jsonb");
        observerHour
            .HasOne<TrafficHour>()
            .WithMany()
            .HasForeignKey(x => x.Start)
            .OnDelete(DeleteBehavior.Cascade);
        observerHour
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Cascade);
        var loopHour = model.Entity<RoutingLoopHour>();
        loopHour.ToTable("routing_loop_hours");
        loopHour.HasKey(x => new { x.Start, x.NodeId });
        loopHour
            .HasOne<TrafficHour>()
            .WithMany()
            .HasForeignKey(x => x.Start)
            .OnDelete(DeleteBehavior.Cascade);
        loopHour
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var resolution = model.Entity<ResolutionDeclineFinding>();
        resolution.ToTable("resolution_decline_findings");
        resolution.Property(f => f.Id).ValueGeneratedNever();
        resolution.ComplexProperty(f => f.Current);
        resolution.ComplexProperty(f => f.Baseline);
        resolution
            .HasIndex(f => new
            {
                f.RegionCode,
                f.PrefixBytes,
                f.MinimumHopPrefixBytes,
                f.Open,
            })
            .IsUnique();
        var loop = model.Entity<RoutingLoopFinding>();
        loop.ToTable("routing_loop_findings");
        loop.Property(x => x.Id).ValueGeneratedNever();
        loop.HasIndex(x => new
            {
                x.NodeId,
                x.MinimumHopPrefixBytes,
                x.Open,
            })
            .IsUnique();
        loop.HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var relayHour = model.Entity<RelayTrafficHour>();
        relayHour.ToTable("relay_traffic_hours");
        relayHour.HasKey(x => new { x.Start, x.NodeId });
        relayHour
            .HasOne<TrafficHour>()
            .WithMany()
            .HasForeignKey(x => x.Start)
            .OnDelete(DeleteBehavior.Cascade);
        relayHour
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var linkHour = model.Entity<LinkTrafficHour>();
        linkHour.ToTable("link_traffic_hours", table =>
            table.HasCheckConstraint(
                "ck_link_traffic_hour_prefix",
                "(\"Evidence\" = 1) = (\"FirstHopPrefix\" IS NOT NULL) AND (\"FirstHopPrefix\" IS NULL OR octet_length(\"FirstHopPrefix\") BETWEEN 1 AND 3)"
            )
        );
        linkHour.HasKey(x => x.Id);
        linkHour.Property(x => x.Id).ValueGeneratedNever();
        linkHour.Property(x => x.Evidence).HasConversion<short>().HasColumnType("smallint");
        linkHour.HasIndex(x => new { x.Start, x.FromNodeId });
        linkHour.HasIndex(x => x.FromNodeId);
        linkHour.HasIndex(x => x.ToNodeId);
        linkHour.HasIndex(x => x.ListenerId);
        linkHour
            .HasOne<TrafficHour>()
            .WithMany()
            .HasForeignKey(x => x.Start)
            .OnDelete(DeleteBehavior.Cascade);
        linkHour
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.FromNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        linkHour
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.ToNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        linkHour
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ListenerId)
            .OnDelete(DeleteBehavior.Cascade);

        var node = model.Entity<MeshNode>();
        node.ToTable("node_information", table =>
        {
            table.HasCheckConstraint(
                "ck_node_public_key_length",
                "octet_length(\"PublicKey\") = 32"
            );
            table.HasCheckConstraint(
                "ck_node_role",
                "\"Role\" IS NULL OR \"Role\" BETWEEN 0 AND 15"
            );
        });
        node.HasKey(x => x.Id);
        node.Property(x => x.Id).ValueGeneratedNever();
        node.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone");
        node.Property(x => x.ModifiedAt).HasColumnType("timestamp with time zone");
        node.HasIndex(x => x.PublicKey).IsUnique();
        node.HasOne(x => x.LocationRegion)
            .WithMany()
            .HasForeignKey(x => x.LocationRegionId)
            .OnDelete(DeleteBehavior.NoAction);
        node.Property(x => x.Location).HasColumnType("geometry(Point,4326)");
        node.Property(x => x.Role).HasConversion<short>().HasColumnType("smallint");
        node.Property(x => x.SourceType).HasColumnType("mesh_node_source_type");
        var locationRegion = node.Property(x => x.LocationRegionId)
            .HasColumnName("LocationRegionId")
            .ValueGeneratedOnAddOrUpdate();
        locationRegion.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        locationRegion.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        node.HasOne(x => x.LatestAdvertPacket)
            .WithMany()
            .HasForeignKey(x => x.LatestAdvertPacketId)
            .OnDelete(DeleteBehavior.Restrict);

        var hearing = model.Entity<MeshNodeRegionHearing>();
        hearing.ToTable("mesh_node_region_hearings", table =>
            table.HasCheckConstraint(
                "ck_mesh_node_region_hearing_region_code",
                "length(\"RegionCode\") > 0"
            )
        );
        hearing.HasKey(x => new { x.MeshNodeId, x.RegionCode });
        hearing
            .HasOne(x => x.MeshNode)
            .WithMany(x => x.HeardInRegions)
            .HasForeignKey(x => x.MeshNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        hearing
            .HasOne(x => x.Region)
            .WithMany()
            .HasForeignKey(x => x.RegionCode)
            .HasPrincipalKey(x => x.Code)
            .OnDelete(DeleteBehavior.Restrict);
        hearing.Property(x => x.LastHeardAt).HasColumnType("timestamp with time zone");

        var observation = model.Entity<StoredNeighbourObservation>();
        observation.ToTable("neighbour_observations", table =>
        {
            table.HasCheckConstraint(
                "ck_neighbour_prefix",
                "\"FirstHopPrefix\" IS NULL OR octet_length(\"FirstHopPrefix\") BETWEEN 1 AND 3"
            );
            table.HasCheckConstraint(
                "ck_neighbour_times",
                "\"FirstHeardAt\" IS NULL OR \"LastHeardAt\" IS NULL OR \"FirstHeardAt\" <= \"LastHeardAt\""
            );
        });
        observation.HasKey(x => x.Id);
        observation.Property(x => x.Id).ValueGeneratedNever();
        observation
            .HasOne<MeshPacket>()
            .WithMany()
            .HasForeignKey(x => x.SourcePacketId)
            .OnDelete(DeleteBehavior.Restrict);
        observation
            .HasOne<MeshPacketReception>()
            .WithMany()
            .HasForeignKey(x => x.SourceReceptionId)
            .OnDelete(DeleteBehavior.Restrict);
        observation
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Restrict);
        observation
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.AdvertiserNodeId)
            .OnDelete(DeleteBehavior.Restrict);
        observation.HasIndex(x => new { x.SourcePacketId, x.ObserverId }).IsUnique();
        observation.HasIndex(x => x.FirstHopPrefix);

        var observer = model.Entity<StoredObserver>();
        observer.ToTable("observers", table =>
            table.HasCheckConstraint(
                "ck_observer_public_key_length",
                "octet_length(\"PublicKey\") = 32"
            )
        );
        observer.HasKey(x => x.Id);
        observer.Property(x => x.Id).ValueGeneratedNever();
        observer.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone");
        observer.Property(x => x.ModifiedAt).HasColumnType("timestamp with time zone");
        observer.Property(x => x.LastStatusAt).IsConcurrencyToken();
        observer.Property(x => x.LastStatusArrival).HasColumnType("timestamp with time zone");
        observer.HasIndex(x => x.PublicKey).IsUnique().HasDatabaseName("ux_observers_key");
        var finding = model.Entity<ObserverReportFinding>();
        finding.ToTable("observer_report_findings");
        finding.HasKey(x => x.Id);
        finding.Property(x => x.Id).ValueGeneratedNever();
        finding.Property(x => x.Assessment).HasConversion<string>();
        finding.Property(x => x.Severity).HasConversion<string>();
        // Checks and recovery share this row. A racing check loses safely instead of
        // merging evidence from two different observations.
        finding.Property(x => x.CheckedAt).IsConcurrencyToken();
        // Open is true while the occurrence is unresolved and null after recovery. The
        // nullable marker allows history and keeps one open occurrence per observer.
        finding
            .HasIndex(x => new { x.ObserverId, x.Open })
            .IsUnique()
            .HasDatabaseName("ux_observer_report_findings_open");
        finding
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Cascade);
        var receptionFinding = model.Entity<ObserverReceptionFinding>();
        receptionFinding.ToTable("observer_reception_findings");
        receptionFinding.Property(x => x.Id).ValueGeneratedNever();
        receptionFinding.HasIndex(x => new { x.ObserverId, x.Open }).IsUnique();
        receptionFinding
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Cascade);
        var activity = model.Entity<RepeaterActivityFinding>();
        activity.ToTable("repeater_activity_findings");
        activity.Property(x => x.Id).ValueGeneratedNever();
        activity.HasIndex(x => new { x.NodeId, x.Open }).IsUnique();
        activity
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var decline = model.Entity<ForwardingDeclineFinding>();
        decline.ToTable("forwarding_decline_findings");
        decline.Property(x => x.Id).ValueGeneratedNever();
        decline.HasIndex(x => new { x.NodeId, x.Open }).IsUnique();
        decline
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var propagation = model.Entity<PropagationFinding>();
        propagation.ToTable("propagation_findings");
        propagation.Property(x => x.Id).ValueGeneratedNever();
        propagation.HasIndex(x => new { x.MinimumHopPrefixBytes, x.RecoveredAt });
        var member = model.Entity<PropagationMember>();
        member.ToTable("propagation_members");
        member.HasKey(x => new { x.PropagationId, x.FindingId });
        propagation
            .HasMany(x => x.Members)
            .WithOne()
            .HasForeignKey(x => x.PropagationId)
            .OnDelete(DeleteBehavior.Cascade);
        member
            .HasOne(x => x.Finding)
            .WithMany()
            .HasForeignKey(x => x.FindingId)
            .OnDelete(DeleteBehavior.Cascade);
        var night = model.Entity<NightGapFinding>();
        night.ToTable("night_gap_findings");
        night.Property(x => x.Id).ValueGeneratedNever();
        night
            .HasIndex(x => new
            {
                x.NodeId,
                x.MinimumHopPrefixBytes,
                x.Open,
            })
            .IsUnique();
        night
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        night.ComplexCollection(
            x => x.Periods,
            periods =>
            {
                periods.ToJson();
                periods
                    .Property(p => p.Sunset)
                    .HasConversion(t => t.ToUnixTimeTicks(), t => Instant.FromUnixTimeTicks(t));
                periods
                    .Property(p => p.Sunrise)
                    .HasConversion(t => t.ToUnixTimeTicks(), t => Instant.FromUnixTimeTicks(t));
                periods
                    .Property(p => p.SilentFrom)
                    .HasConversion(t => t.ToUnixTimeTicks(), t => Instant.FromUnixTimeTicks(t));
                periods
                    .Property(p => p.ReturnedAt)
                    .HasConversion(t => t.ToUnixTimeTicks(), t => Instant.FromUnixTimeTicks(t));
            }
        );
        var distant = model.Entity<DistantLinkFinding>();
        distant.ToTable("distant_link_findings");
        distant.Property(x => x.Id).ValueGeneratedNever();
        distant.Property(x => x.Evidence).HasConversion<short>().HasColumnType("smallint");
        distant
            .HasIndex(x => new
            {
                x.FromNodeId,
                x.ToNodeId,
                x.MinimumHopPrefixBytes,
                x.Open,
            })
            .IsUnique()
            .HasDatabaseName("ux_distant_link_findings_open");
        distant
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.FromNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        distant
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.ToNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var route = model.Entity<RouteChangeFinding>();
        route.ToTable("route_change_findings");
        route.Property(f => f.Id).ValueGeneratedNever();
        route
            .HasIndex(f => new
            {
                f.FromNodeId,
                f.ToNodeId,
                f.MinimumHopPrefixBytes,
                f.Open,
            })
            .IsUnique()
            .HasDatabaseName("ux_route_change_findings_open");
        route
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(f => f.FromNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        route
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(f => f.ToNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        route
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(f => f.BridgeNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var linkDecline = model.Entity<LinkDeclineFinding>();
        linkDecline.ToTable("link_decline_findings");
        linkDecline.Property(x => x.Id).ValueGeneratedNever();
        linkDecline.Property(x => x.Evidence).HasConversion<short>().HasColumnType("smallint");
        linkDecline
            .HasIndex(x => new
            {
                x.FromNodeId,
                x.ToNodeId,
                x.Evidence,
                x.MinimumHopPrefixBytes,
                x.Open,
            })
            .IsUnique()
            .HasDatabaseName("ux_link_decline_findings_open");
        linkDecline
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.FromNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        linkDecline
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.ToNodeId)
            .OnDelete(DeleteBehavior.Cascade);
        var measurement = model.Entity<DeviceMeasurement>();
        measurement.ToTable("device_measurements");
        measurement.HasKey(x => x.Id);
        measurement.Property(x => x.Id).ValueGeneratedNever();
        measurement.Property(x => x.Metric).HasConversion<string>();
        measurement.Property(x => x.Source).HasConversion<string>();
        measurement.HasIndex(x => new
        {
            x.Compacted,
            x.SampledAt,
            x.NodeId,
        });
        var telemetry = model.Entity<TelemetryHour>();
        telemetry.ToTable("telemetry_hours");
        telemetry.HasKey(h => h.Id);
        telemetry.Property(h => h.Id).ValueGeneratedNever();
        telemetry.Property(h => h.Metric).HasConversion<string>();
        telemetry.Property(h => h.Source).HasConversion<string>();
        telemetry.HasIndex(h => new { h.NodeId, h.Start });
        telemetry.HasIndex(h => h.Start);
        telemetry
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(h => h.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        telemetry
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(h => h.ReporterNodeId)
            .OnDelete(DeleteBehavior.SetNull);
        var boundary = model.Entity<TelemetryBoundary>();
        var removed = model.Entity<RemovedSensorAdvert>();
        removed.ToTable("removed_sensor_adverts");
        removed.HasKey(m => new { m.NodeId, m.PayloadHash });
        removed
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(m => m.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        boundary.ToTable("telemetry_boundaries");
        boundary.HasKey(b => b.NodeId);
        boundary
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(b => b.NodeId)
            .OnDelete(DeleteBehavior.Cascade);
        measurement
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.NodeId)
            .OnDelete(DeleteBehavior.Restrict);
        measurement
            .HasOne<MeshNode>()
            .WithMany()
            .HasForeignKey(x => x.ReporterNodeId)
            .OnDelete(DeleteBehavior.Restrict);
        measurement
            .HasOne<StoredPacketContent>()
            .WithMany()
            .HasForeignKey(x => x.ContentId)
            .OnDelete(DeleteBehavior.Restrict);
        // Status samples have no content. For signed adverts all hearings share one content ID.
        measurement
            .HasIndex(x => new
            {
                x.NodeId,
                x.Metric,
                x.Source,
                x.SampledAt,
                x.ContentId,
            })
            .IsUnique()
            .AreNullsDistinct(false)
            .HasDatabaseName("ux_device_measurements_sample");
        var broker = model.Entity<StoredBroker>();
        broker.ToTable("brokers");
        broker.HasKey(x => x.Id);
        broker.Property(x => x.Id).ValueGeneratedNever();
        broker.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone");
        broker.Property(x => x.ModifiedAt).HasColumnType("timestamp with time zone");
        broker.HasIndex(x => x.Endpoint).IsUnique().HasDatabaseName("ux_brokers_endpoint");
        var region = model.Entity<StoredRegion>();
        region.ToTable("regions", table =>
            table.HasCheckConstraint(
                "ck_region_codes",
                "length(\"Code\") > 0 AND \"CountryCode\" ~ '^[A-Z]{2}$'"
            )
        );
        region.HasKey(x => x.Id);
        region.Property(x => x.Id).ValueGeneratedNever();
        region.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone");
        region.Property(x => x.ModifiedAt).HasColumnType("timestamp with time zone");
        region.HasAlternateKey(x => x.Code).HasName("ux_regions_code");
        region.Property(x => x.Shape).HasColumnType("geometry(MultiPolygon,4326)");
        region.HasIndex(x => x.Shape).HasMethod("gist").HasDatabaseName("ix_regions_shape_gist");

        var quarterly = model.Entity<StoredReceptionTypeCount>();
        quarterly.ToTable("reception_type_counts", table =>
        {
            table.HasCheckConstraint(
                "ck_reception_type_count_nonnegative",
                "\"ReceptionCount\" >= 0"
            );
            table.HasCheckConstraint(
                "ck_reception_type_count_quarter_hour_aligned",
                "extract(minute from \"BucketStart\" AT TIME ZONE 'UTC')::integer % 15 = 0 AND extract(second from \"BucketStart\" AT TIME ZONE 'UTC') = 0"
            );
            table.HasCheckConstraint(
                "ck_reception_type_count_type",
                "\"PacketType\" BETWEEN 0 AND 15"
            );
        });
        quarterly.HasKey(x => x.Id);
        quarterly.Property(x => x.Id).ValueGeneratedNever();
        quarterly.Property(x => x.PacketType).HasConversion<short>().HasColumnType("smallint");
        quarterly
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Restrict);
        quarterly
            .HasOne<StoredRegion>()
            .WithMany()
            .HasForeignKey(x => x.RegionCode)
            .HasPrincipalKey(x => x.Code)
            .OnDelete(DeleteBehavior.Restrict);
        quarterly
            .HasIndex(x => new
            {
                x.BucketStart,
                x.ObserverId,
                x.RegionCode,
                x.PacketType,
            })
            .IsUnique();
        var daily = model.Entity<StoredDailyReceptionTypeCount>();
        daily.ToTable("daily_reception_type_counts", table =>
        {
            table.HasCheckConstraint(
                "ck_daily_reception_type_count_nonnegative",
                "\"ReceptionCount\" >= 0"
            );
            table.HasCheckConstraint(
                "ck_daily_reception_type_count_type",
                "\"PacketType\" BETWEEN 0 AND 15"
            );
            table.HasCheckConstraint(
                "ck_daily_reception_type_count_day_aligned",
                "extract(hour from \"DayStart\" AT TIME ZONE 'UTC') = 0 AND extract(minute from \"DayStart\" AT TIME ZONE 'UTC') = 0 AND extract(second from \"DayStart\" AT TIME ZONE 'UTC') = 0"
            );
        });
        daily.HasKey(x => x.Id);
        daily.Property(x => x.Id).ValueGeneratedNever();
        daily.Property(x => x.PacketType).HasConversion<short>().HasColumnType("smallint");
        daily
            .HasOne<StoredObserver>()
            .WithMany()
            .HasForeignKey(x => x.ObserverId)
            .OnDelete(DeleteBehavior.Restrict);
        daily
            .HasOne<StoredRegion>()
            .WithMany()
            .HasForeignKey(x => x.RegionCode)
            .HasPrincipalKey(x => x.Code)
            .OnDelete(DeleteBehavior.Restrict);
        daily
            .HasIndex(x => new
            {
                x.DayStart,
                x.ObserverId,
                x.RegionCode,
                x.PacketType,
            })
            .IsUnique();

        var scope = model.Entity<TransportScope>();
        scope.ToTable("transport_scopes", table =>
            table.HasCheckConstraint("ck_scope_name", "length(btrim(\"Name\")) > 0")
        );
        scope.HasKey(x => x.Id);
        scope.Property(x => x.Id).ValueGeneratedNever();
        scope.Property(x => x.Name).UseCollation("C");
        scope.Property(x => x.Shape).HasColumnType("geometry(MultiPolygon,4326)");
        scope.HasIndex(x => x.Name).IsUnique();
        var scopeCandidate = model.Entity<PacketScopeCandidate>();
        scopeCandidate.ToTable("packet_scope_candidates");
        scopeCandidate.HasKey(x => new { x.PacketId, x.ScopeId });
        scopeCandidate
            .HasOne<MeshPacket>()
            .WithMany()
            .HasForeignKey(x => x.PacketId)
            .OnDelete(DeleteBehavior.Cascade);
        scopeCandidate
            .HasOne<TransportScope>()
            .WithMany()
            .HasForeignKey(x => x.ScopeId)
            .OnDelete(DeleteBehavior.Restrict);
        model.HasPostgresExtension("postgis");
    }
}
