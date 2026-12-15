using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class NetworkVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ApprovedBy",
                table: "Networks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "BaseId",
                table: "Networks",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "Networks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "Networks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SubmittedBy",
                table: "Networks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "Used",
                table: "Networks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Warnings",
                table: "Networks",
                type: "TEXT",
                nullable: true);

            // Until now every imported network was taken into use at once, so nothing is left to approve. 3 = Approved.
            migrationBuilder.Sql("UPDATE \"Networks\" SET \"Status\" = 3, \"Used\" = 1;");

            migrationBuilder.CreateTable(
                name: "NetworkLog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    NetworkId = table.Column<int>(type: "INTEGER", nullable: false),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false),
                    User = table.Column<string>(type: "TEXT", nullable: false),
                    Action = table.Column<int>(type: "INTEGER", nullable: false),
                    FromId = table.Column<int>(type: "INTEGER", nullable: true),
                    Note = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NetworkLog", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NetworkLog_NetworkId",
                table: "NetworkLog",
                column: "NetworkId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NetworkLog");

            migrationBuilder.DropColumn(
                name: "ApprovedBy",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "BaseId",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "SubmittedBy",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "Used",
                table: "Networks");

            migrationBuilder.DropColumn(
                name: "Warnings",
                table: "Networks");
        }
    }
}
