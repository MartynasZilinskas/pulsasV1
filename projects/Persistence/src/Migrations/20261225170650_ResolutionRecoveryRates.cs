using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ResolutionRecoveryRates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "FirstBaselineRate",
                table: "resolution_decline_findings",
                type: "numeric",
                nullable: false,
                defaultValue: 0m
            );

            migrationBuilder.AddColumn<decimal>(
                name: "SecondBaselineRate",
                table: "resolution_decline_findings",
                type: "numeric",
                nullable: false,
                defaultValue: 0m
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FirstBaselineRate",
                table: "resolution_decline_findings"
            );

            migrationBuilder.DropColumn(
                name: "SecondBaselineRate",
                table: "resolution_decline_findings"
            );
        }
    }
}
