using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HourlyTraffic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AdvertRejectionProcessed",
                table: "packet_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<bool>(
                name: "TrafficCompacted",
                table: "packet_receptions",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateTable(
                name: "traffic_hours",
                columns: table => new
                {
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    CompletedAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    MinimumHopPrefixBytes = table.Column<int>(type: "integer", nullable: false),
                    Totals = table.Column<string>(type: "jsonb", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_traffic_hours", x => x.Start);
                }
            );

            migrationBuilder.CreateTable(
                name: "observer_traffic_hours",
                columns: table => new
                {
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    ObserverId = table.Column<Guid>(type: "uuid", nullable: false),
                    Totals = table.Column<string>(type: "jsonb", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_observer_traffic_hours", x => new
                    {
                        x.Start,
                        x.ObserverId,
                    });
                    table.ForeignKey(
                        name: "FK_observer_traffic_hours_observers_ObserverId",
                        column: x => x.ObserverId,
                        principalTable: "observers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_observer_traffic_hours_traffic_hours_Start",
                        column: x => x.Start,
                        principalTable: "traffic_hours",
                        principalColumn: "Start",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "relay_traffic_hours",
                columns: table => new
                {
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    NodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    Receptions = table.Column<long>(type: "bigint", nullable: false),
                    WirePackets = table.Column<long>(type: "bigint", nullable: false),
                    Payloads = table.Column<long>(type: "bigint", nullable: false),
                    Observers = table.Column<long>(type: "bigint", nullable: false),
                    HopPositions = table.Column<long>(type: "bigint", nullable: false),
                    NonAdvertPayloads = table.Column<long>(type: "bigint", nullable: false),
                    NetworkNonAdvertPayloads = table.Column<long>(type: "bigint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_relay_traffic_hours", x => new { x.Start, x.NodeId });
                    table.ForeignKey(
                        name: "FK_relay_traffic_hours_node_information_NodeId",
                        column: x => x.NodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_relay_traffic_hours_traffic_hours_Start",
                        column: x => x.Start,
                        principalTable: "traffic_hours",
                        principalColumn: "Start",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_receptions_TrafficCompacted_ArrivedAt",
                table: "packet_receptions",
                columns: new[] { "TrafficCompacted", "ArrivedAt" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_observer_traffic_hours_ObserverId",
                table: "observer_traffic_hours",
                column: "ObserverId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_relay_traffic_hours_NodeId",
                table: "relay_traffic_hours",
                column: "NodeId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "observer_traffic_hours");

            migrationBuilder.DropTable(name: "relay_traffic_hours");

            migrationBuilder.DropTable(name: "traffic_hours");

            migrationBuilder.DropIndex(
                name: "IX_packet_receptions_TrafficCompacted_ArrivedAt",
                table: "packet_receptions"
            );

            migrationBuilder.DropColumn(
                name: "AdvertRejectionProcessed",
                table: "packet_receptions"
            );

            migrationBuilder.DropColumn(name: "TrafficCompacted", table: "packet_receptions");
        }
    }
}
