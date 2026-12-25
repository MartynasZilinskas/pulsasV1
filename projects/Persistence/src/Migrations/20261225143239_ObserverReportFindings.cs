using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ObserverReportFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Instant>(
                name: "LastStatusArrival",
                table: "observers",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.AddColumn<long>(
                name: "StatusIntervalSeconds",
                table: "observers",
                type: "bigint",
                nullable: true
            );

            migrationBuilder.AddColumn<long>(
                name: "LastStatusGapSeconds",
                table: "observers",
                type: "bigint",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "observer_report_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ObserverId = table.Column<Guid>(type: "uuid", nullable: false),
                    RegionCodes = table.Column<string[]>(type: "text[]", nullable: false),
                    Assessment = table.Column<string>(type: "text", nullable: false),
                    Severity = table.Column<string>(type: "text", nullable: false),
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
                    LastStatusArrival = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    LastPacketArrival = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    ExpectedStatusSeconds = table.Column<long>(type: "bigint", nullable: true),
                    ExpectedPacketSeconds = table.Column<long>(type: "bigint", nullable: true),
                    Open = table.Column<bool>(type: "boolean", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_observer_report_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_observer_report_findings_observers_ObserverId",
                        column: x => x.ObserverId,
                        principalTable: "observers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "ux_observer_report_findings_open",
                table: "observer_report_findings",
                columns: new[] { "ObserverId", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "observer_report_findings");

            migrationBuilder.DropColumn(name: "LastStatusArrival", table: "observers");

            migrationBuilder.DropColumn(name: "StatusIntervalSeconds", table: "observers");

            migrationBuilder.DropColumn(name: "LastStatusGapSeconds", table: "observers");
        }
    }
}
