using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class CenterWork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CenterOrders",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Region = table.Column<string>(type: "TEXT", nullable: false),
                    Instance = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceId = table.Column<int>(type: "INTEGER", nullable: false),
                    Scope = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Element = table.Column<string>(type: "TEXT", nullable: false),
                    PlannedFrom = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PlannedTo = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Crew = table.Column<string>(type: "TEXT", nullable: false),
                    OutageId = table.Column<int>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PersonHours = table.Column<double>(type: "REAL", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CenterOrders", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CenterOutages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Region = table.Column<string>(type: "TEXT", nullable: false),
                    Key = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceId = table.Column<int>(type: "INTEGER", nullable: false),
                    Scope = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<int>(type: "INTEGER", nullable: false),
                    Cause = table.Column<int>(type: "INTEGER", nullable: false),
                    ForceMajeure = table.Column<bool>(type: "INTEGER", nullable: false),
                    Device = table.Column<string>(type: "TEXT", nullable: false),
                    Feeder = table.Column<string>(type: "TEXT", nullable: false),
                    Section = table.Column<string>(type: "TEXT", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EstimatedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EnergyKwh = table.Column<double>(type: "REAL", nullable: false),
                    Customers = table.Column<int>(type: "INTEGER", nullable: false),
                    CustomersOut = table.Column<int>(type: "INTEGER", nullable: false),
                    StationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CenterOutages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CenterOrders_Region_Instance_SourceId",
                table: "CenterOrders",
                columns: new[] { "Region", "Instance", "SourceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CenterOrders_Region_Scope_Status",
                table: "CenterOrders",
                columns: new[] { "Region", "Scope", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_CenterOutages_EndedAt",
                table: "CenterOutages",
                column: "EndedAt");

            migrationBuilder.CreateIndex(
                name: "IX_CenterOutages_Region_Key",
                table: "CenterOutages",
                columns: new[] { "Region", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CenterOutages_Region_Scope_StartedAt",
                table: "CenterOutages",
                columns: new[] { "Region", "Scope", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CenterOrders");

            migrationBuilder.DropTable(
                name: "CenterOutages");
        }
    }
}
