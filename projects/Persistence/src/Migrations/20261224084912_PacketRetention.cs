using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PacketRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RetentionDeferred",
                table: "packets",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<bool>(
                name: "RetentionDeferred",
                table: "packet_contents",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateTable(
                name: "traffic_pruning_hours",
                columns: table => new
                {
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_traffic_pruning_hours", x => x.Start);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_packets_RetentionDeferred_Id",
                table: "packets",
                columns: new[] { "RetentionDeferred", "Id" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_contents_RetentionDeferred_Id",
                table: "packet_contents",
                columns: new[] { "RetentionDeferred", "Id" }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "traffic_pruning_hours");

            migrationBuilder.DropIndex(name: "IX_packets_RetentionDeferred_Id", table: "packets");

            migrationBuilder.DropIndex(
                name: "IX_packet_contents_RetentionDeferred_Id",
                table: "packet_contents"
            );

            migrationBuilder.DropColumn(name: "RetentionDeferred", table: "packets");

            migrationBuilder.DropColumn(name: "RetentionDeferred", table: "packet_contents");
        }
    }
}
