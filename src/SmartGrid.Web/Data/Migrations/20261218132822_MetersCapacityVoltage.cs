using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class MetersCapacityVoltage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MeterRegisters",
                columns: table => new
                {
                    Number = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Kwh = table.Column<double>(type: "REAL", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MeterRegisters", x => x.Number);
                });

            migrationBuilder.CreateTable(
                name: "StationEnergy",
                columns: table => new
                {
                    Station = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    Hour = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Probe = table.Column<bool>(type: "INTEGER", nullable: false),
                    Kwh = table.Column<double>(type: "REAL", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StationEnergy", x => new { x.Station, x.Hour, x.Probe });
                });

            migrationBuilder.CreateIndex(
                name: "IX_MeterRegisters_At",
                table: "MeterRegisters",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_StationEnergy_Hour",
                table: "StationEnergy",
                column: "Hour");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MeterRegisters");

            migrationBuilder.DropTable(
                name: "StationEnergy");
        }
    }
}
