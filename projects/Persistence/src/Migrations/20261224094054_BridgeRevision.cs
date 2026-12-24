using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BridgeRevision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "TopologyRevision",
                table: "identity_gate",
                type: "bigint",
                nullable: false,
                defaultValue: 0L
            );

            migrationBuilder.UpdateData(
                table: "identity_gate",
                keyColumn: "Id",
                keyValue: 1,
                column: "TopologyRevision",
                value: 0L
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "TopologyRevision", table: "identity_gate");
        }
    }
}
