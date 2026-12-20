using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PacketGrouping : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "TraceProgressLength",
                table: "packets",
                type: "smallint",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "DisplayAlias",
                table: "packet_contents",
                type: "character varying(54)",
                maxLength: 54,
                nullable: true,
                collation: "C"
            );

            migrationBuilder.CreateIndex(
                name: "ux_packet_contents_display_alias",
                table: "packet_contents",
                column: "DisplayAlias",
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_packet_contents_display_alias",
                table: "packet_contents"
            );

            migrationBuilder.DropColumn(name: "TraceProgressLength", table: "packets");

            migrationBuilder.DropColumn(name: "DisplayAlias", table: "packet_contents");
        }
    }
}
