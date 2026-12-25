using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RouteChangeFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "route_change_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FromNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    BridgeNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    Open = table.Column<bool>(type: "boolean", nullable: true),
                    DetectedAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    CheckedAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    RecoveredAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    From = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    To = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    BaselineFrom = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    CoverageUnknown = table.Column<bool>(type: "boolean", nullable: false),
                    BaselineCoveredHours = table.Column<int>(type: "integer", nullable: false),
                    RecentCoveredHours = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    PreviousHops = table.Column<int>(type: "integer", nullable: false),
                    CurrentHops = table.Column<int>(type: "integer", nullable: true),
                    PreviousAlternatives = table.Column<int>(type: "integer", nullable: false),
                    CurrentAlternatives = table.Column<int>(type: "integer", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_route_change_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_route_change_findings_node_information_BridgeNodeId",
                        column: x => x.BridgeNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_route_change_findings_node_information_FromNodeId",
                        column: x => x.FromNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_route_change_findings_node_information_ToNodeId",
                        column: x => x.ToNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_route_change_findings_BridgeNodeId",
                table: "route_change_findings",
                column: "BridgeNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_route_change_findings_ToNodeId",
                table: "route_change_findings",
                column: "ToNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "ux_route_change_findings_open",
                table: "route_change_findings",
                columns: new[] { "FromNodeId", "ToNodeId", "MinimumHopPrefixBytes", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "route_change_findings");
        }
    }
}
