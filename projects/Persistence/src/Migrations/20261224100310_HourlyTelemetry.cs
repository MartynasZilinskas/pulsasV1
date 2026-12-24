using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HourlyTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Compacted",
                table: "device_measurements",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateTable(
                name: "removed_sensor_adverts",
                columns: table => new
                {
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    PayloadHash = table.Column<byte[]>(type: "bytea", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_removed_sensor_adverts", x => new
                    {
                        x.NodeId,
                        x.PayloadHash,
                    });
                    table.ForeignKey(
                        name: "FK_removed_sensor_adverts_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "telemetry_boundaries",
                columns: table => new
                {
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    PrunedBefore = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telemetry_boundaries", x => x.NodeId);
                    table.ForeignKey(
                        name: "FK_telemetry_boundaries_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "telemetry_hours",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReporterNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    Metric = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    Count = table.Column<int>(type: "integer", nullable: false),
                    Minimum = table.Column<decimal>(type: "numeric", nullable: true),
                    Maximum = table.Column<decimal>(type: "numeric", nullable: true),
                    Sum = table.Column<decimal>(type: "numeric", nullable: true),
                    First = table.Column<decimal>(type: "numeric", nullable: false),
                    FirstAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    Last = table.Column<decimal>(type: "numeric", nullable: false),
                    LastAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    LastArrival = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    LastSampleId = table.Column<Guid>(type: "uuid", nullable: false),
                    Increment = table.Column<decimal>(type: "numeric", nullable: true),
                    CoveredSeconds = table.Column<double>(type: "double precision", nullable: true),
                    Changes = table.Column<int>(type: "integer", nullable: true),
                    Resets = table.Column<int>(type: "integer", nullable: true),
                    LastResetAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telemetry_hours", x => x.Id);
                    table.ForeignKey(
                        name: "FK_telemetry_hours_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_telemetry_hours_node_information_ReporterNodeId",
                        column: x => x.ReporterNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_device_measurements_Compacted_SampledAt_NodeId",
                table: "device_measurements",
                columns: new[] { "Compacted", "SampledAt", "NodeId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_telemetry_hours_NodeId_Start",
                table: "telemetry_hours",
                columns: new[] { "NodeId", "Start" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_telemetry_hours_ReporterNodeId",
                table: "telemetry_hours",
                column: "ReporterNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_telemetry_hours_Start",
                table: "telemetry_hours",
                column: "Start"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "removed_sensor_adverts");

            migrationBuilder.DropTable(name: "telemetry_boundaries");

            migrationBuilder.DropTable(name: "telemetry_hours");

            migrationBuilder.DropIndex(
                name: "IX_device_measurements_Compacted_SampledAt_NodeId",
                table: "device_measurements"
            );

            migrationBuilder.DropColumn(name: "Compacted", table: "device_measurements");
        }
    }
}
