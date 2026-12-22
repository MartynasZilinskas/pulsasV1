using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ObserverNodesAndDeviceUptime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder
                .AlterDatabase()
                .Annotation(
                    "Npgsql:Enum:advert_signature_error_kind",
                    "invalid_app_data_length,invalid_public_key_length,invalid_signature_length,public_key_import_rejected,signature_mismatch,uninitialized_app_data,uninitialized_public_key,uninitialized_signature,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:advert_signature_status",
                    "invalid_signature,malformed,not_checked,verified"
                )
                .Annotation("Npgsql:Enum:candidate_confidence", "strong,unknown,weak")
                .Annotation(
                    "Npgsql:Enum:candidate_reason",
                    "neighbour_support,prefix_match,region_match,region_mismatch,unique_known_prefix_match,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:channel_kind",
                    "explicit_key,hashtag,standard_public,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:mesh_node_source_type",
                    "mesh_core_map,mqtt_broker,observed_advert,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:packet_association",
                    "confirmed_fixture,offline_import,publisher_asserted_rx,unverified"
                )
                .Annotation(
                    "Npgsql:Enum:scope_resolution_status",
                    "ambiguous,matched,not_assessed,share,unresolved,unscoped,wildcard"
                )
                .Annotation("Npgsql:PostgresExtension:postgis", ",,")
                .OldAnnotation(
                    "Npgsql:Enum:advert_signature_error_kind",
                    "invalid_app_data_length,invalid_public_key_length,invalid_signature_length,public_key_import_rejected,signature_mismatch,uninitialized_app_data,uninitialized_public_key,uninitialized_signature,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:advert_signature_status",
                    "invalid_signature,malformed,not_checked,verified"
                )
                .OldAnnotation("Npgsql:Enum:candidate_confidence", "strong,unknown,weak")
                .OldAnnotation(
                    "Npgsql:Enum:candidate_reason",
                    "neighbour_support,prefix_match,region_match,region_mismatch,unique_known_prefix_match,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:channel_kind",
                    "explicit_key,hashtag,standard_public,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:mesh_node_source_type",
                    "mesh_core_map,observed_advert,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:packet_association",
                    "confirmed_fixture,offline_import,publisher_asserted_rx,unverified"
                )
                .OldAnnotation(
                    "Npgsql:Enum:scope_resolution_status",
                    "ambiguous,matched,not_assessed,share,unresolved,unscoped,wildcard"
                )
                .OldAnnotation("Npgsql:PostgresExtension:postgis", ",,");

            migrationBuilder.AddColumn<long>(
                name: "DeviceUptimeSeconds",
                table: "observers",
                type: "bigint",
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "DeviceUptimeSeconds", table: "observers");

            migrationBuilder
                .AlterDatabase()
                .Annotation(
                    "Npgsql:Enum:advert_signature_error_kind",
                    "invalid_app_data_length,invalid_public_key_length,invalid_signature_length,public_key_import_rejected,signature_mismatch,uninitialized_app_data,uninitialized_public_key,uninitialized_signature,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:advert_signature_status",
                    "invalid_signature,malformed,not_checked,verified"
                )
                .Annotation("Npgsql:Enum:candidate_confidence", "strong,unknown,weak")
                .Annotation(
                    "Npgsql:Enum:candidate_reason",
                    "neighbour_support,prefix_match,region_match,region_mismatch,unique_known_prefix_match,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:channel_kind",
                    "explicit_key,hashtag,standard_public,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:mesh_node_source_type",
                    "mesh_core_map,observed_advert,unknown"
                )
                .Annotation(
                    "Npgsql:Enum:packet_association",
                    "confirmed_fixture,offline_import,publisher_asserted_rx,unverified"
                )
                .Annotation(
                    "Npgsql:Enum:scope_resolution_status",
                    "ambiguous,matched,not_assessed,share,unresolved,unscoped,wildcard"
                )
                .Annotation("Npgsql:PostgresExtension:postgis", ",,")
                .OldAnnotation(
                    "Npgsql:Enum:advert_signature_error_kind",
                    "invalid_app_data_length,invalid_public_key_length,invalid_signature_length,public_key_import_rejected,signature_mismatch,uninitialized_app_data,uninitialized_public_key,uninitialized_signature,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:advert_signature_status",
                    "invalid_signature,malformed,not_checked,verified"
                )
                .OldAnnotation("Npgsql:Enum:candidate_confidence", "strong,unknown,weak")
                .OldAnnotation(
                    "Npgsql:Enum:candidate_reason",
                    "neighbour_support,prefix_match,region_match,region_mismatch,unique_known_prefix_match,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:channel_kind",
                    "explicit_key,hashtag,standard_public,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:mesh_node_source_type",
                    "mesh_core_map,mqtt_broker,observed_advert,unknown"
                )
                .OldAnnotation(
                    "Npgsql:Enum:packet_association",
                    "confirmed_fixture,offline_import,publisher_asserted_rx,unverified"
                )
                .OldAnnotation(
                    "Npgsql:Enum:scope_resolution_status",
                    "ambiguous,matched,not_assessed,share,unresolved,unscoped,wildcard"
                )
                .OldAnnotation("Npgsql:PostgresExtension:postgis", ",,");
        }
    }
}
