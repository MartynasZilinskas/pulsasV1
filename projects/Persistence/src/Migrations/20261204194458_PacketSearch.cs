using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PacketSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DisplayAlias",
                table: "packets",
                type: "character varying(52)",
                maxLength: 52,
                nullable: true,
                collation: "C"
            );

            migrationBuilder.AddColumn<string>(
                name: "VerifiedAdvertKey",
                table: "packet_contents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true,
                collation: "C"
            );

            migrationBuilder.AddColumn<string>(
                name: "VerifiedAdvertName",
                table: "packet_contents",
                type: "text",
                nullable: true,
                collation: "C"
            );

            migrationBuilder.CreateIndex(
                name: "ux_packets_display_alias",
                table: "packets",
                column: "DisplayAlias",
                unique: true,
                filter: "\"DisplayAlias\" IS NOT NULL"
            );

            migrationBuilder.AddCheckConstraint(
                name: "ck_packet_display_alias",
                table: "packets",
                sql: "\"DisplayAlias\" ~ '^[0-9A-HJKMNP-TV-Z]{10,52}$'"
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_contents_VerifiedAdvertKey",
                table: "packet_contents",
                column: "VerifiedAdvertKey",
                filter: "\"VerifiedAdvertKey\" IS NOT NULL"
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_contents_VerifiedAdvertName",
                table: "packet_contents",
                column: "VerifiedAdvertName",
                filter: "\"VerifiedAdvertName\" IS NOT NULL"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "ux_packets_display_alias", table: "packets");

            migrationBuilder.DropCheckConstraint(name: "ck_packet_display_alias", table: "packets");

            migrationBuilder.DropIndex(
                name: "IX_packet_contents_VerifiedAdvertKey",
                table: "packet_contents"
            );

            migrationBuilder.DropIndex(
                name: "IX_packet_contents_VerifiedAdvertName",
                table: "packet_contents"
            );

            migrationBuilder.DropColumn(name: "DisplayAlias", table: "packets");

            migrationBuilder.DropColumn(name: "VerifiedAdvertKey", table: "packet_contents");

            migrationBuilder.DropColumn(name: "VerifiedAdvertName", table: "packet_contents");
        }
    }
}
