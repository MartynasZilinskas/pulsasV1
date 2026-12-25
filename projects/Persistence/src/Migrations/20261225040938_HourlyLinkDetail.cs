using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HourlyLinkDetail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Instant>(
                name: "LinksCompletedAt",
                table: "traffic_hours",
                type: "timestamp with time zone",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "link_traffic_hours",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Start = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    FromNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToNodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ListenerId = table.Column<Guid>(type: "uuid", nullable: true),
                    Evidence = table.Column<short>(type: "smallint", nullable: false),
                    FirstHopPrefix = table.Column<byte[]>(type: "bytea", nullable: true),
                    FirstAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    LastAt = table.Column<Instant>(
                        type: "timestamp with time zone",
                        nullable: false
                    ),
                    Receptions = table.Column<long>(type: "bigint", nullable: false),
                    SnrSum = table.Column<double>(type: "double precision", nullable: false),
                    SnrCount = table.Column<long>(type: "bigint", nullable: false),
                    RssiSum = table.Column<long>(type: "bigint", nullable: false),
                    RssiCount = table.Column<long>(type: "bigint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_link_traffic_hours", x => x.Id);
                    table.CheckConstraint(
                        "ck_link_traffic_hour_prefix",
                        "(\"Evidence\" = 1) = (\"FirstHopPrefix\" IS NOT NULL) AND (\"FirstHopPrefix\" IS NULL OR octet_length(\"FirstHopPrefix\") BETWEEN 1 AND 3)"
                    );
                    table.ForeignKey(
                        name: "FK_link_traffic_hours_node_information_FromNodeId",
                        column: x => x.FromNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_link_traffic_hours_node_information_ToNodeId",
                        column: x => x.ToNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_link_traffic_hours_observers_ListenerId",
                        column: x => x.ListenerId,
                        principalTable: "observers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_link_traffic_hours_traffic_hours_Start",
                        column: x => x.Start,
                        principalTable: "traffic_hours",
                        principalColumn: "Start",
                        onDelete: ReferentialAction.Cascade
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_link_traffic_hours_FromNodeId",
                table: "link_traffic_hours",
                column: "FromNodeId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_link_traffic_hours_ListenerId",
                table: "link_traffic_hours",
                column: "ListenerId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_link_traffic_hours_Start_FromNodeId",
                table: "link_traffic_hours",
                columns: new[] { "Start", "FromNodeId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_link_traffic_hours_ToNodeId",
                table: "link_traffic_hours",
                column: "ToNodeId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "link_traffic_hours");

            migrationBuilder.DropColumn(name: "LinksCompletedAt", table: "traffic_hours");
        }
    }
}
