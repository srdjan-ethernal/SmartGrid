using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
{
    /// <inheritdoc />
    public partial class CallPlaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "MapX",
                table: "MeteringPoints",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MapY",
                table: "MeteringPoints",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MapX",
                table: "Calls",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MapY",
                table: "Calls",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MapX",
                table: "MeteringPoints");

            migrationBuilder.DropColumn(
                name: "MapY",
                table: "MeteringPoints");

            migrationBuilder.DropColumn(
                name: "MapX",
                table: "Calls");

            migrationBuilder.DropColumn(
                name: "MapY",
                table: "Calls");
        }
    }
}
