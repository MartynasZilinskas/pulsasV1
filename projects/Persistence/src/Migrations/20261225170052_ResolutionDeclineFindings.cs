using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ResolutionDeclineFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "resolution_decline_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RegionCode = table.Column<string>(type: "text", nullable: false),
                    PrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    BaselineDays = table.Column<int>(type: "integer", nullable: false),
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
                    BaselineTo = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    CoverageUnknown = table.Column<bool>(type: "boolean", nullable: false),
                    Prefixes = table.Column<string[]>(type: "text[]", nullable: false),
                    NewCollisions = table.Column<string[]>(type: "text[]", nullable: false),
                    Baseline_Ambiguous = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Excluded = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Pending = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Rejected = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Resolved = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Unknown = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Unresolved = table.Column<long>(type: "bigint", nullable: false),
                    Baseline_Unsupported = table.Column<long>(type: "bigint", nullable: false),
                    Current_Ambiguous = table.Column<long>(type: "bigint", nullable: false),
                    Current_Excluded = table.Column<long>(type: "bigint", nullable: false),
                    Current_Pending = table.Column<long>(type: "bigint", nullable: false),
                    Current_Rejected = table.Column<long>(type: "bigint", nullable: false),
                    Current_Resolved = table.Column<long>(type: "bigint", nullable: false),
                    Current_Unknown = table.Column<long>(type: "bigint", nullable: false),
                    Current_Unresolved = table.Column<long>(type: "bigint", nullable: false),
                    Current_Unsupported = table.Column<long>(type: "bigint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resolution_decline_findings", x => x.Id);
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_resolution_decline_findings_RegionCode_PrefixBytes_MinimumH~",
                table: "resolution_decline_findings",
                columns: new[] { "RegionCode", "PrefixBytes", "MinimumHopPrefixBytes", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "resolution_decline_findings");
        }
    }
}
