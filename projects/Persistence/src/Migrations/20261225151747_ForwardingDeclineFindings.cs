using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ForwardingDeclineFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "forwarding_decline_findings",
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
                    LastAdvert = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    Forwarded = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedForwarded = table.Column<long>(type: "bigint", nullable: false),
                    RegionalTraffic = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedRegionalTraffic = table.Column<long>(type: "bigint", nullable: false),
                    ReportingObservers = table.Column<int>(type: "integer", nullable: false),
                    UsualObservers = table.Column<int>(type: "integer", nullable: false),
                    BaselineDays = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    InsufficientEvidence = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_forwarding_decline_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_forwarding_decline_findings_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_forwarding_decline_findings_NodeId_Open",
                table: "forwarding_decline_findings",
                columns: new[] { "NodeId", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "forwarding_decline_findings");
        }
    }
}
