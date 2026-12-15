using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class LowVoltage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MeteringPoints_Station",
                table: "MeteringPoints");

            migrationBuilder.AddColumn<string>(
                name: "LowFeeder",
                table: "Outages",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "LowFeeder",
                table: "MeteringPoints",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "LowFeeder",
                table: "Calls",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "MeteringPoint",
                table: "Calls",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_MeteringPoints_Station_LowFeeder",
                table: "MeteringPoints",
                columns: new[] { "Station", "LowFeeder" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MeteringPoints_Station_LowFeeder",
                table: "MeteringPoints");

            migrationBuilder.DropColumn(
                name: "LowFeeder",
                table: "Outages");

            migrationBuilder.DropColumn(
                name: "LowFeeder",
                table: "MeteringPoints");

            migrationBuilder.DropColumn(
                name: "LowFeeder",
                table: "Calls");

            migrationBuilder.DropColumn(
                name: "MeteringPoint",
                table: "Calls");

            migrationBuilder.CreateIndex(
                name: "IX_MeteringPoints_Station",
                table: "MeteringPoints",
                column: "Station");
        }
    }
}
