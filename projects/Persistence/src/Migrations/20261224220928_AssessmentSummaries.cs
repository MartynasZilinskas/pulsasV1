using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AssessmentSummaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SummaryStored",
                table: "reception_path_assessments",
                type: "boolean",
                nullable: false,
                defaultValue: false
            );

            migrationBuilder.CreateIndex(
                name: "IX_reception_path_assessments_SummaryStored_ReceptionId",
                table: "reception_path_assessments",
                columns: new[] { "SummaryStored", "ReceptionId" }
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_reception_path_assessments_SummaryStored_ReceptionId",
                table: "reception_path_assessments"
            );

            migrationBuilder.DropColumn(name: "SummaryStored", table: "reception_path_assessments");
        }
    }
}
