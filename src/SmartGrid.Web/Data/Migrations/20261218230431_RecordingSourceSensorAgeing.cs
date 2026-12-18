using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class RecordingSourceSensorAgeing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "AgedHours",
                table: "Sensors",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<DateTime>(
                name: "AgeingAt",
                table: "Sensors",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "AgeingHours",
                table: "Sensors",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "FaultRecordings",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_FaultRecordings_Source",
                table: "FaultRecordings",
                column: "Source");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FaultRecordings_Source",
                table: "FaultRecordings");

            migrationBuilder.DropColumn(
                name: "AgedHours",
                table: "Sensors");

            migrationBuilder.DropColumn(
                name: "AgeingAt",
                table: "Sensors");

            migrationBuilder.DropColumn(
                name: "AgeingHours",
                table: "Sensors");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "FaultRecordings");
        }
    }
}
