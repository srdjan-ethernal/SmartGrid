using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
{
    /// <inheritdoc />
    public partial class MeterPhase : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Phase",
                table: "MeteringPoints",
                type: "character varying(4)",
                maxLength: 4,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Phase",
                table: "MeteringPoints");
        }
    }
}
