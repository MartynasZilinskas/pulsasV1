using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DistantLinkFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "distant_link_findings",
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
                    FirstObserved = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    LastObserved = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    Receptions = table.Column<long>(type: "bigint", nullable: false),
                    ActiveHours = table.Column<int>(type: "integer", nullable: false),
                    PriorCoveredHours = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    DistanceKm = table.Column<double>(type: "double precision", nullable: false),
                    ThresholdKm = table.Column<double>(type: "double precision", nullable: false),
                    FromLocationSource = table.Column<string>(type: "text", nullable: false),
                    ToLocationSource = table.Column<string>(type: "text", nullable: false),
                    HistoryUnknown = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_distant_link_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_distant_link_findings_node_information_FromNodeId",
                        column: x => x.FromNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_distant_link_findings_node_information_ToNodeId",
                        column: x => x.ToNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_distant_link_findings_ToNodeId",
                table: "distant_link_findings",
                column: "ToNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "ux_distant_link_findings_open",
                table: "distant_link_findings",
                columns: new[] { "FromNodeId", "ToNodeId", "MinimumHopPrefixBytes", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "distant_link_findings");
        }
    }
}
