using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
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
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Week = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Station = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Below = table.Column<int>(type: "INTEGER", nullable: false),
                    Above = table.Column<int>(type: "INTEGER", nullable: false),
                    Severe = table.Column<int>(type: "INTEGER", nullable: false),
                    MinPu = table.Column<double>(type: "REAL", nullable: false),
                    MaxPu = table.Column<double>(type: "REAL", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VoltageDeviations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VoltageWeeks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Week = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Samples = table.Column<int>(type: "INTEGER", nullable: false),
                    Stations = table.Column<int>(type: "INTEGER", nullable: false)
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
