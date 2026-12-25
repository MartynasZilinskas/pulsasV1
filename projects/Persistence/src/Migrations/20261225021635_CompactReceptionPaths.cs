using Microsoft.EntityFrameworkCore.Migrations;
using Pulsas.Persistence.Paths;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CompactReceptionPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_packets_path_steps_LastPathStepId_ContentId",
                table: "packets"
            );

            migrationBuilder.DropTable(name: "candidate_neighbour_supports");

            migrationBuilder.DropTable(name: "path_segment_candidates");

            migrationBuilder.DropTable(name: "path_segments");

            migrationBuilder.DropTable(name: "path_step_candidates");

            migrationBuilder.DropTable(name: "path_steps");

            migrationBuilder.DropIndex(
                name: "IX_reception_path_assessments_HopsProjected_ReceptionId",
                table: "reception_path_assessments"
            );

            migrationBuilder.DropIndex(
                name: "IX_reception_path_assessments_SummaryStored_ReceptionId",
                table: "reception_path_assessments"
            );

            migrationBuilder.DropIndex(
                name: "IX_packets_LastPathStepId_ContentId",
                table: "packets"
            );

            migrationBuilder.DropColumn(name: "Width", table: "resolved_hops");

            migrationBuilder.DropColumn(name: "HopsProjected", table: "reception_path_assessments");

            migrationBuilder.DropColumn(name: "SummaryStored", table: "reception_path_assessments");

            migrationBuilder.DropColumn(name: "LastPathStepId", table: "packets");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<short>(
                name: "Width",
                table: "resolved_hops",
                type: "smallint",
                nullable: false,
                defaultValue: (short)0
            );

            migrationBuilder.AddColumn<bool>(
                name: "HopsProjected",
                table: "reception_path_assessments",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<bool>(
                name: "SummaryStored",
                table: "reception_path_assessments",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.AddColumn<Guid>(
                name: "LastPathStepId",
                table: "packets",
                type: "uuid",
                nullable: true
            );

            migrationBuilder.CreateTable(
                name: "path_steps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidatesInitialized = table.Column<bool>(type: "boolean", nullable: false),
                    ContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentStepId = table.Column<Guid>(type: "uuid", nullable: true),
                    Position = table.Column<short>(type: "smallint", nullable: false),
                    Prefix = table.Column<byte[]>(type: "bytea", nullable: false),
                    Width = table.Column<short>(type: "smallint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_path_steps", x => x.Id);
                    table.UniqueConstraint("AK_path_steps_Id_ContentId", x => new
                    {
                        x.Id,
                        x.ContentId,
                    });
                    table.CheckConstraint(
                        "ck_step_position",
                        "(\"ParentStepId\" IS NULL AND \"Position\" = 0) OR (\"ParentStepId\" IS NOT NULL AND \"Position\" > 0)"
                    );
                    table.CheckConstraint(
                        "ck_step_prefix",
                        "\"Width\" BETWEEN 1 AND 3 AND octet_length(\"Prefix\") = \"Width\""
                    );
                    table.ForeignKey(
                        name: "FK_path_steps_packet_contents_ContentId",
                        column: x => x.ContentId,
                        principalTable: "packet_contents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_path_steps_path_steps_ParentStepId_ContentId",
                        columns: x => new { x.ParentStepId, x.ContentId },
                        principalTable: "path_steps",
                        principalColumns: new[] { "Id", "ContentId" },
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "path_segments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PathStepId = table.Column<Guid>(type: "uuid", nullable: false),
                    PacketId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<short>(type: "smallint", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_path_segments", x => x.Id);
                    table.UniqueConstraint("AK_path_segments_Id_PathStepId", x => new
                    {
                        x.Id,
                        x.PathStepId,
                    });
                    table.CheckConstraint("ck_path_segment_position", "\"Position\" >= 0");
                    table.ForeignKey(
                        name: "FK_path_segments_packets_PacketId",
                        column: x => x.PacketId,
                        principalTable: "packets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_path_segments_path_steps_PathStepId",
                        column: x => x.PathStepId,
                        principalTable: "path_steps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "path_step_candidates",
                columns: table => new
                {
                    PathStepId = table.Column<Guid>(type: "uuid", nullable: false),
                    MeshNodeId = table.Column<Guid>(type: "uuid", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_path_step_candidates", x => new
                    {
                        x.PathStepId,
                        x.MeshNodeId,
                    });
                    table.ForeignKey(
                        name: "FK_path_step_candidates_node_information_MeshNodeId",
                        column: x => x.MeshNodeId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_path_step_candidates_path_steps_PathStepId",
                        column: x => x.PathStepId,
                        principalTable: "path_steps",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "path_segment_candidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeInfoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Confidence = table.Column<PacketCandidateConfidence>(
                        type: "candidate_confidence",
                        nullable: false
                    ),
                    PathSegmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PathStepId = table.Column<Guid>(type: "uuid", nullable: false),
                    Reasons = table.Column<PacketCandidateReason[]>(
                        type: "candidate_reason[]",
                        nullable: false
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_path_segment_candidates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_path_segment_candidates_node_information_NodeInfoId",
                        column: x => x.NodeInfoId,
                        principalTable: "node_information",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_path_segment_candidates_path_segments_PathSegmentId",
                        columns: x => new { x.PathSegmentId, x.PathStepId },
                        principalTable: "path_segments",
                        principalColumns: new[] { "Id", "PathStepId" },
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_path_segment_candidates_path_step_candidates_PathStepId_Nod~",
                        columns: x => new { x.PathStepId, x.NodeInfoId },
                        principalTable: "path_step_candidates",
                        principalColumns: new[] { "PathStepId", "MeshNodeId" },
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateTable(
                name: "candidate_neighbour_supports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AnchorSegmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    NeighbourObservationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetReceptionId = table.Column<Guid>(type: "uuid", nullable: true),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_candidate_neighbour_supports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_candidate_neighbour_supports_neighbour_observations_Neighbo~",
                        column: x => x.NeighbourObservationId,
                        principalTable: "neighbour_observations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_candidate_neighbour_supports_packet_receptions_TargetRecept~",
                        column: x => x.TargetReceptionId,
                        principalTable: "packet_receptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                    table.ForeignKey(
                        name: "FK_candidate_neighbour_supports_path_segment_candidates_Candid~",
                        column: x => x.CandidateId,
                        principalTable: "path_segment_candidates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade
                    );
                    table.ForeignKey(
                        name: "FK_candidate_neighbour_supports_path_segments_AnchorSegmentId",
                        column: x => x.AnchorSegmentId,
                        principalTable: "path_segments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict
                    );
                }
            );

            migrationBuilder.CreateIndex(
                name: "IX_reception_path_assessments_HopsProjected_ReceptionId",
                table: "reception_path_assessments",
                columns: new[] { "HopsProjected", "ReceptionId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_reception_path_assessments_SummaryStored_ReceptionId",
                table: "reception_path_assessments",
                columns: new[] { "SummaryStored", "ReceptionId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_packets_LastPathStepId_ContentId",
                table: "packets",
                columns: new[] { "LastPathStepId", "ContentId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_candidate_neighbour_supports_AnchorSegmentId",
                table: "candidate_neighbour_supports",
                column: "AnchorSegmentId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_candidate_neighbour_supports_CandidateId",
                table: "candidate_neighbour_supports",
                column: "CandidateId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_candidate_neighbour_supports_NeighbourObservationId",
                table: "candidate_neighbour_supports",
                column: "NeighbourObservationId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_candidate_neighbour_supports_TargetReceptionId",
                table: "candidate_neighbour_supports",
                column: "TargetReceptionId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_segment_candidates_NodeInfoId",
                table: "path_segment_candidates",
                column: "NodeInfoId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_segment_candidates_PathSegmentId_PathStepId",
                table: "path_segment_candidates",
                columns: new[] { "PathSegmentId", "PathStepId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_segment_candidates_PathStepId_NodeInfoId",
                table: "path_segment_candidates",
                columns: new[] { "PathStepId", "NodeInfoId" }
            );

            migrationBuilder.CreateIndex(
                name: "ux_candidate_segment_node",
                table: "path_segment_candidates",
                columns: new[] { "PathSegmentId", "NodeInfoId" },
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_segments_PacketId_Position",
                table: "path_segments",
                columns: new[] { "PacketId", "Position" },
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_segments_PathStepId",
                table: "path_segments",
                column: "PathStepId"
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_step_candidates_MeshNodeId",
                table: "path_step_candidates",
                column: "MeshNodeId"
            );

            migrationBuilder
                .CreateIndex(
                    name: "IX_path_steps_ContentId_ParentStepId_Width_Prefix",
                    table: "path_steps",
                    columns: new[] { "ContentId", "ParentStepId", "Width", "Prefix" },
                    unique: true
                )
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_path_steps_ParentStepId_ContentId",
                table: "path_steps",
                columns: new[] { "ParentStepId", "ContentId" }
            );

            migrationBuilder.CreateIndex(
                name: "IX_path_steps_Prefix",
                table: "path_steps",
                column: "Prefix"
            );

            migrationBuilder.AddForeignKey(
                name: "FK_packets_path_steps_LastPathStepId_ContentId",
                table: "packets",
                columns: new[] { "LastPathStepId", "ContentId" },
                principalTable: "path_steps",
                principalColumns: new[] { "Id", "ContentId" },
                onDelete: ReferentialAction.Restrict
            );
        }
    }
}
