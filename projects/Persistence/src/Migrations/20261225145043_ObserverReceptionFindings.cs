using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ObserverReceptionFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "observer_reception_findings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ObserverId = table.Column<Guid>(type: "uuid", nullable: false),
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
                    Receptions = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedReceptions = table.Column<long>(type: "bigint", nullable: false),
                    PeerReceptions = table.Column<long>(type: "bigint", nullable: false),
                    BaselineDays = table.Column<int>(type: "integer", nullable: false),
                    PeerCount = table.Column<int>(type: "integer", nullable: false),
                    NoiseFloor = table.Column<double>(type: "double precision", nullable: true),
                    MinimumRssi = table.Column<double>(type: "double precision", nullable: true),
                    MaximumRssi = table.Column<double>(type: "double precision", nullable: true),
                    InsufficientEvidence = table.Column<bool>(type: "boolean", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_observer_reception_findings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_observer_reception_findings_observers_ObserverId",
                        column: x => x.ObserverId,
                        principalTable: "observers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_observer_reception_findings_ObserverId_Open",
                table: "observer_reception_findings",
                columns: new[] { "ObserverId", "Open" },
                unique: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "observer_reception_findings");
        }
    }
}
