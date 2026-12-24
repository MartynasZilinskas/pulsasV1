using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeviceMeasurements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "device_measurements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReporterNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ContentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Metric = table.Column<string>(type: "text", nullable: false),
                    Value = table.Column<decimal>(type: "numeric", nullable: false),
                    SampledAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: true
                    ),
                    ArrivedAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_measurements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_device_measurements_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_device_measurements_node_information_ReporterNodeId",
                        column: x => x.ReporterNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_device_measurements_packet_contents_ContentId",
                        column: x => x.ContentId,
                        principalTable: "packet_contents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_device_measurements_ContentId",
                table: "device_measurements",
                column: "ContentId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_device_measurements_ReporterNodeId",
                table: "device_measurements",
                column: "ReporterNodeId"
            );

            migrationBuilder
                .CreateIndex(
                    name: "ux_device_measurements_sample",
                    table: "device_measurements",
                    columns: new[] { "NodeId", "Metric", "Source", "SampledAt", "ContentId" },
                    unique: true
                )
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "device_measurements");
        }
    }
}
