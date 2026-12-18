using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class RiskAndLosses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FeederLossesKw",
                table: "History",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.CreateTable(
                name: "EnergyDays",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Day = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Feeder = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    InKwh = table.Column<double>(type: "REAL", nullable: false),
                    PvKwh = table.Column<double>(type: "REAL", nullable: false),
                    LossKwh = table.Column<double>(type: "REAL", nullable: false),
                    Hours = table.Column<double>(type: "REAL", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnergyDays", x => new { x.Key, x.Day, x.Feeder });
                });

            migrationBuilder.CreateTable(
                name: "Weather",
                columns: table => new
                {
                    From = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Probe = table.Column<bool>(type: "INTEGER", nullable: false),
                    To = table.Column<DateTime>(type: "TEXT", nullable: false),
                    GustKmh = table.Column<double>(type: "REAL", nullable: false),
                    Celsius = table.Column<double>(type: "REAL", nullable: false),
                    IceMm = table.Column<double>(type: "REAL", nullable: false),
                    SnowCm = table.Column<double>(type: "REAL", nullable: false),
                    Lightning = table.Column<bool>(type: "INTEGER", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    EnteredAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Weather", x => new { x.From, x.Probe });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EnergyDays");

            migrationBuilder.DropTable(
                name: "Weather");

            migrationBuilder.DropColumn(
                name: "FeederLossesKw",
                table: "History");
        }
    }
}
