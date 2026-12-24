using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ResolvedHops : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HopsProjected",
                table: "reception_path_assessments",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateTable(
                name: "resolved_hops",
                columns: table => new
                {
                    ReceptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<short>(type: "smallint", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Width = table.Column<short>(type: "smallint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resolved_hops", x => new { x.ReceptionId, x.Position });
                    table.ForeignKey(
                        name: "FK_resolved_hops_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_resolved_hops_reception_path_assessments_ReceptionId",
                        column: x => x.ReceptionId,
                        principalTable: "reception_path_assessments",
                        principalColumn: "ReceptionId",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_reception_path_assessments_HopsProjected_ReceptionId",
                table: "reception_path_assessments",
                columns: new[] { "HopsProjected", "ReceptionId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_resolved_hops_NodeId_ReceptionId_Position",
                table: "resolved_hops",
                columns: new[] { "NodeId", "ReceptionId", "Position" }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "resolved_hops");

            migrationBuilder.DropIndex(
                name: "IX_reception_path_assessments_HopsProjected_ReceptionId",
                table: "reception_path_assessments"
            );

            migrationBuilder.DropColumn(name: "HopsProjected", table: "reception_path_assessments");
        }
    }
}
