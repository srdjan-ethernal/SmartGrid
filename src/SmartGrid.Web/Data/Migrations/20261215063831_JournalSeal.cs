using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class JournalSeal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Hash",
                table: "Events",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
            // The journal only grows. Not even the application may change or remove an entry.
            // A later migration that rebuilds this table must create these again.
            migrationBuilder.Sql("""
                CREATE TRIGGER "EventsAreFinal" BEFORE UPDATE ON "Events" BEGIN SELECT RAISE(ABORT, 'Zapisi dnevnika se ne menjaju i ne brišu.'); END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER "EventsAreNotRemoved" BEFORE DELETE ON "Events" BEGIN SELECT RAISE(ABORT, 'Zapisi dnevnika se ne menjaju i ne brišu.'); END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TRIGGER "EventsAreFinal";""");
            migrationBuilder.Sql("""DROP TRIGGER "EventsAreNotRemoved";""");
            migrationBuilder.DropColumn(
                name: "Hash",
                table: "Events");
        }
    }
}
