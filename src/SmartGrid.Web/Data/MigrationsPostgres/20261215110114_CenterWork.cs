using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Region = table.Column<string>(type: "text", nullable: false),
                    Instance = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceId = table.Column<int>(type: "integer", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Priority = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Element = table.Column<string>(type: "text", nullable: false),
                    PlannedFrom = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    PlannedTo = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    Crew = table.Column<string>(type: "text", nullable: false),
                    OutageId = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    PersonHours = table.Column<double>(type: "double precision", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CenterOrders", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CenterOutages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Region = table.Column<string>(type: "text", nullable: false),
                    Key = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceId = table.Column<int>(type: "integer", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    Cause = table.Column<int>(type: "integer", nullable: false),
                    ForceMajeure = table.Column<bool>(type: "boolean", nullable: false),
                    Device = table.Column<string>(type: "text", nullable: false),
                    Feeder = table.Column<string>(type: "text", nullable: false),
                    Section = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    EstimatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    EnergyKwh = table.Column<double>(type: "double precision", nullable: false),
                    Customers = table.Column<int>(type: "integer", nullable: false),
                    CustomersOut = table.Column<int>(type: "integer", nullable: false),
                    StationsJson = table.Column<string>(type: "text", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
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
