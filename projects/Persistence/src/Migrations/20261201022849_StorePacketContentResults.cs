using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.Persistence.Packets;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StorePacketContentResults : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_packets_chat_messages_ChatMessageId",
                table: "packets"
            );

            migrationBuilder.DropIndex(name: "IX_packets_ChatMessageId", table: "packets");

            migrationBuilder.DropColumn(name: "ChatMessageId", table: "packets");

            migrationBuilder.DropColumn(name: "DecodedPayload", table: "packets");

            migrationBuilder.DropColumn(name: "DecoderRevision", table: "packets");

            migrationBuilder.DropColumn(name: "SignatureCheckedAt", table: "packets");

            migrationBuilder.DropColumn(name: "SignatureFailureReason", table: "packets");

            migrationBuilder.DropColumn(name: "SignatureStatus", table: "packets");

            migrationBuilder.AddColumn<string[]>(
                name: "PathPrefixes",
                table: "packets",
                type: "text[]",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "AdvertRejection",
                table: "packet_contents",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<Guid>(
                name: "ChatMessageId",
                table: "packet_contents",
                type: "uuid",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "GroupTextNoMatchRevision",
                table: "packet_contents",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "PayloadFacts",
                table: "packet_contents",
                type: "json",
                nullable: true
            );

            migrationBuilder.AddColumn<Instant>(
                name: "SignatureCheckedAt",
                table: "packet_contents",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<AdvertSignatureErrorKind>(
                name: "SignatureFailureReason",
                table: "packet_contents",
                type: "advert_signature_error_kind",
                nullable: true
            );

            migrationBuilder.AddColumn<AdvertSignatureStatus>(
                name: "SignatureStatus",
                table: "packet_contents",
                type: "advert_signature_status",
                nullable: false,
                defaultValue: AdvertSignatureStatus.NotChecked
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_contents_ChatMessageId",
                table: "packet_contents",
                column: "ChatMessageId"
            );

            migrationBuilder.AddForeignKey(
                name: "FK_packet_contents_chat_messages_ChatMessageId",
                table: "packet_contents",
                column: "ChatMessageId",
                principalTable: "chat_messages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "GroupTextNoMatchRevision", table: "packet_contents");
            migrationBuilder.DropForeignKey(
                name: "FK_packet_contents_chat_messages_ChatMessageId",
                table: "packet_contents"
            );

            migrationBuilder.DropIndex(
                name: "IX_packet_contents_ChatMessageId",
                table: "packet_contents"
            );

            migrationBuilder.DropColumn(name: "PathPrefixes", table: "packets");

            migrationBuilder.DropColumn(name: "AdvertRejection", table: "packet_contents");

            migrationBuilder.DropColumn(name: "ChatMessageId", table: "packet_contents");

            migrationBuilder.DropColumn(name: "PayloadFacts", table: "packet_contents");

            migrationBuilder.DropColumn(name: "SignatureCheckedAt", table: "packet_contents");

            migrationBuilder.DropColumn(name: "SignatureFailureReason", table: "packet_contents");

            migrationBuilder.DropColumn(name: "SignatureStatus", table: "packet_contents");

            migrationBuilder.AddColumn<string>(
                name: "DecodedPayload",
                table: "packets",
                type: "jsonb",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "DecoderRevision",
                table: "packets",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<Instant>(
                name: "SignatureCheckedAt",
                table: "packets",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<AdvertSignatureErrorKind>(
                name: "SignatureFailureReason",
                table: "packets",
                type: "advert_signature_error_kind",
                nullable: true
            );

            migrationBuilder.AddColumn<AdvertSignatureStatus>(
                name: "SignatureStatus",
                table: "packets",
                type: "advert_signature_status",
                nullable: false,
                defaultValue: AdvertSignatureStatus.NotChecked
            );

            migrationBuilder.AddColumn<Guid>(
                name: "ChatMessageId",
                table: "packets",
                type: "uuid",
                nullable: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_packets_ChatMessageId",
                table: "packets",
                column: "ChatMessageId"
            );

            migrationBuilder.AddForeignKey(
                name: "FK_packets_chat_messages_ChatMessageId",
                table: "packets",
                column: "ChatMessageId",
                principalTable: "chat_messages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict
            );
        }
    }
}
