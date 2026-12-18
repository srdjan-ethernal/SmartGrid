using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class StockAndSky : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CloudPercent",
                table: "Weather",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StockItemId",
                table: "OrderMaterialRow",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StockItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 150, nullable: false),
                    Unit = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Warehouse = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Quantity = table.Column<double>(type: "REAL", nullable: false),
                    Minimum = table.Column<double>(type: "REAL", nullable: false),
                    PerCableFault = table.Column<double>(type: "REAL", nullable: false),
                    PerOverheadFault = table.Column<double>(type: "REAL", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StockMoves",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Quantity = table.Column<double>(type: "REAL", nullable: false),
                    OrderId = table.Column<int>(type: "INTEGER", nullable: true),
                    Note = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    User = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockMoves", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StockItems_Name_Warehouse",
                table: "StockItems",
                columns: new[] { "Name", "Warehouse" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StockMoves_OrderId",
                table: "StockMoves",
                column: "OrderId");

            migrationBuilder.CreateIndex(
                name: "IX_StockMoves_Scope_ItemId",
                table: "StockMoves",
                columns: new[] { "Scope", "ItemId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StockItems");

            migrationBuilder.DropTable(
                name: "StockMoves");

            migrationBuilder.DropColumn(
                name: "CloudPercent",
                table: "Weather");

            migrationBuilder.DropColumn(
                name: "StockItemId",
                table: "OrderMaterialRow");
        }
    }
}
