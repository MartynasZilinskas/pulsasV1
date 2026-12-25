using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RoutingLoopFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Instant>(
                name: "LoopsCompletedAt",
                table: "traffic_hours",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "routing_loop_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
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
                    AffectedReceptions = table.Column<long>(type: "bigint", nullable: false),
                    EligibleReceptions = table.Column<long>(type: "bigint", nullable: false),
                    DistinctPayloads = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    CoverageUnknown = table.Column<bool>(type: "boolean", nullable: false),
                    ExampleIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_routing_loop_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_routing_loop_findings_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "routing_loop_hours",
                columns: table => new
                {
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    AffectedReceptions = table.Column<long>(type: "bigint", nullable: false),
                    PayloadIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    ExampleIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_routing_loop_hours", x => new { x.Start, x.NodeId });
                    table.ForeignKey(
                        name: "FK_routing_loop_hours_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_routing_loop_hours_traffic_hours_Start",
                        column: x => x.Start,
                        principalTable: "traffic_hours",
                        principalColumn: "Start",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_routing_loop_findings_NodeId_MinimumHopPrefixBytes_Open",
                table: "routing_loop_findings",
                columns: new[] { "NodeId", "MinimumHopPrefixBytes", "Open" },
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_routing_loop_hours_NodeId",
                table: "routing_loop_hours",
                column: "NodeId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "routing_loop_findings");

            migrationBuilder.DropTable(name: "routing_loop_hours");

            migrationBuilder.DropColumn(name: "LoopsCompletedAt", table: "traffic_hours");
        }
    }
}
