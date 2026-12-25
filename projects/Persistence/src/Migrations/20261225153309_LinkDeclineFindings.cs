using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkDeclineFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "link_decline_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FromNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Evidence = table.Column<short>(type: "smallint", nullable: false),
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
                    LastObserved = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    RecentHours = table.Column<int>(type: "integer", nullable: false),
                    BaselineHours = table.Column<int>(type: "integer", nullable: false),
                    RecentCoveredHours = table.Column<int>(type: "integer", nullable: false),
                    BaselineCoveredHours = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    CoverageUnknown = table.Column<bool>(type: "boolean", nullable: false),
                    Lost = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_link_decline_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_link_decline_findings_node_information_FromNodeId",
                        column: x => x.FromNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_link_decline_findings_node_information_ToNodeId",
                        column: x => x.ToNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_link_decline_findings_ToNodeId",
                table: "link_decline_findings",
                column: "ToNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "ux_link_decline_findings_open",
                table: "link_decline_findings",
                columns: new[]
                {
                    "FromNodeId",
                    "ToNodeId",
                    "Evidence",
                    "MinimumHopPrefixBytes",
                    "Open",
                },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "link_decline_findings");
        }
    }
}
