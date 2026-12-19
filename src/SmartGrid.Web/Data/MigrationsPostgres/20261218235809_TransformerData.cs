using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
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
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Scope = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Station = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RatedKva = table.Column<double>(type: "double precision", nullable: true),
                    OilRise = table.Column<double>(type: "double precision", nullable: false),
                    LossRatio = table.Column<double>(type: "double precision", nullable: false),
                    OilExponent = table.Column<double>(type: "double precision", nullable: false),
                    WindingExponent = table.Column<double>(type: "double precision", nullable: false),
                    HotSpotGradient = table.Column<double>(type: "double precision", nullable: false),
                    OilHours = table.Column<double>(type: "double precision", nullable: false),
                    Report = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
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
