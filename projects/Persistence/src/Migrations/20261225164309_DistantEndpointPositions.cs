using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DistantEndpointPositions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "FromLatitude",
                table: "distant_link_findings",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "FromLongitude",
                table: "distant_link_findings",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "ToLatitude",
                table: "distant_link_findings",
                type: "double precision",
                nullable: true
            );

            migrationBuilder.AddColumn<double>(
                name: "ToLongitude",
                table: "distant_link_findings",
                type: "double precision",
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "FromLatitude", table: "distant_link_findings");

            migrationBuilder.DropColumn(name: "FromLongitude", table: "distant_link_findings");

            migrationBuilder.DropColumn(name: "ToLatitude", table: "distant_link_findings");

            migrationBuilder.DropColumn(name: "ToLongitude", table: "distant_link_findings");
        }
    }
}
