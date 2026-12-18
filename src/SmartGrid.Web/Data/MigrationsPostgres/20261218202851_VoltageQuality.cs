using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
{
    /// <inheritdoc />
    public partial class VoltageQuality : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VoltageDeviations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Week = table.Column<DateOnly>(type: "date", nullable: false),
                    Station = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Below = table.Column<int>(type: "integer", nullable: false),
                    Above = table.Column<int>(type: "integer", nullable: false),
                    Severe = table.Column<int>(type: "integer", nullable: false),
                    MinPu = table.Column<double>(type: "double precision", nullable: false),
                    MaxPu = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoltageDeviations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VoltageWeeks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Week = table.Column<DateOnly>(type: "date", nullable: false),
                    Samples = table.Column<int>(type: "integer", nullable: false),
                    Stations = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoltageWeeks", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VoltageDeviations_Key_Week_Station",
                table: "VoltageDeviations",
                columns: new[] { "Key", "Week", "Station" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VoltageWeeks_Key_Week",
                table: "VoltageWeeks",
                columns: new[] { "Key", "Week" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VoltageDeviations");

            migrationBuilder.DropTable(
                name: "VoltageWeeks");
        }
    }
}
