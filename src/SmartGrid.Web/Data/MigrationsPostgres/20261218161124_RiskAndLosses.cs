using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
{
    /// <inheritdoc />
    public partial class RiskAndLosses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double[]>(
                name: "FeederLossesKw",
                table: "History",
                type: "double precision[]",
                nullable: false,
                defaultValue: new double[0]);

            migrationBuilder.CreateTable(
                name: "EnergyDays",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Feeder = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    InKwh = table.Column<double>(type: "double precision", nullable: false),
                    PvKwh = table.Column<double>(type: "double precision", nullable: false),
                    LossKwh = table.Column<double>(type: "double precision", nullable: false),
                    Hours = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnergyDays", x => new { x.Key, x.Day, x.Feeder });
                });

            migrationBuilder.CreateTable(
                name: "Weather",
                columns: table => new
                {
                    From = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Probe = table.Column<bool>(type: "boolean", nullable: false),
                    To = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    GustKmh = table.Column<double>(type: "double precision", nullable: false),
                    Celsius = table.Column<double>(type: "double precision", nullable: false),
                    IceMm = table.Column<double>(type: "double precision", nullable: false),
                    SnowCm = table.Column<double>(type: "double precision", nullable: false),
                    Lightning = table.Column<bool>(type: "boolean", nullable: false),
                    Source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    EnteredAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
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
