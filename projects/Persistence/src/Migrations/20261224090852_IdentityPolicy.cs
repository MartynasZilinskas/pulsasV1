using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IdentityPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FirstHopInvalidated",
                table: "packet_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<bool>(
                name: "Suppressed",
                table: "packet_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<bool>(
                name: "Removed",
                table: "device_measurements",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateTable(
                name: "identity_gate",
                columns: table => new { Id = table.Column<int>(type: "integer", nullable: false) },
                constraints: table =>
                {
                    table.PrimaryKey("PK_identity_gate", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "identity_policies",
                columns: table => new
                {
                    PublicKey = table.Column<byte[]>(type: "bytea", nullable: false),
                    Excluded = table.Column<bool>(type: "boolean", nullable: false),
                    Blocked = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_identity_policies", x => x.PublicKey);
                }
            );

            migrationBuilder.InsertData(table: "identity_gate", column: "Id", value: 1);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "identity_gate");

            migrationBuilder.DropTable(name: "identity_policies");

            migrationBuilder.DropColumn(name: "FirstHopInvalidated", table: "packet_receptions");

            migrationBuilder.DropColumn(name: "Suppressed", table: "packet_receptions");

            migrationBuilder.DropColumn(name: "Removed", table: "device_measurements");
        }
    }
}
