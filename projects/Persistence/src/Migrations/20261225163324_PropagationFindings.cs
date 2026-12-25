using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PropagationFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "propagation_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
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
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_propagation_findings", x => x.Id);
                }
            );

            migrationBuilder.CreateTable(
                name: "propagation_members",
                columns: table => new
                {
                    PropagationId = table.Column<Guid>(type: "uuid", nullable: false),
                    FindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    FirstObserved = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    LastObserved = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    ActiveHours = table.Column<int>(type: "integer", nullable: false),
                    Receptions = table.Column<long>(type: "bigint", nullable: false),
                    FromArea = table.Column<string>(type: "text", nullable: false),
                    ToArea = table.Column<string>(type: "text", nullable: false),
                    FromLatitude = table.Column<double>(type: "double precision", nullable: false),
                    FromLongitude = table.Column<double>(type: "double precision", nullable: false),
                    ToLatitude = table.Column<double>(type: "double precision", nullable: false),
                    ToLongitude = table.Column<double>(type: "double precision", nullable: false),
                    CoverageChanged = table.Column<bool>(type: "boolean", nullable: false),
                    PositionsChanged = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_propagation_members", x => new
                    {
                        x.PropagationId,
                        x.FindingId,
                    });
                    table.ForeignKey(
                        name: "FK_propagation_members_distant_link_findings_FindingId",
                        column: x => x.FindingId,
                        principalTable: "distant_link_findings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_propagation_members_propagation_findings_PropagationId",
                        column: x => x.PropagationId,
                        principalTable: "propagation_findings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_propagation_findings_MinimumHopPrefixBytes_RecoveredAt",
                table: "propagation_findings",
                columns: new[] { "MinimumHopPrefixBytes", "RecoveredAt" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_propagation_members_FindingId",
                table: "propagation_members",
                column: "FindingId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "propagation_members");

            migrationBuilder.DropTable(name: "propagation_findings");
        }
    }
}
