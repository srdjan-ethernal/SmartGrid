using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class TransformerData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TransformerData",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Station = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    RatedKva = table.Column<double>(type: "REAL", nullable: true),
                    OilRise = table.Column<double>(type: "REAL", nullable: false),
                    LossRatio = table.Column<double>(type: "REAL", nullable: false),
                    OilExponent = table.Column<double>(type: "REAL", nullable: false),
                    WindingExponent = table.Column<double>(type: "REAL", nullable: false),
                    HotSpotGradient = table.Column<double>(type: "REAL", nullable: false),
                    OilHours = table.Column<double>(type: "REAL", nullable: false),
                    Report = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TransformerData", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TransformerData_Scope_Station",
                table: "TransformerData",
                columns: new[] { "Scope", "Station" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TransformerData");
        }
    }
}
