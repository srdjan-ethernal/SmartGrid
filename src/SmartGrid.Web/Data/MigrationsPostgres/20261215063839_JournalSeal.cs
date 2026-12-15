using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartGrid.Web.Data.MigrationsPostgres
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
                type: "text",
                nullable: false,
                defaultValue: "");
            // The journal only grows. Not even the application may change or remove an entry.
            migrationBuilder.Sql("""
                CREATE FUNCTION "JournalIsFinal"() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'Zapisi dnevnika se ne menjaju i ne brišu.'; END $$;
                CREATE TRIGGER "EventsAreFinal" BEFORE UPDATE OR DELETE ON "Events" FOR EACH ROW EXECUTE FUNCTION "JournalIsFinal"();
                CREATE TRIGGER "EventsAreNotEmptied" BEFORE TRUNCATE ON "Events" FOR EACH STATEMENT EXECUTE FUNCTION "JournalIsFinal"();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "EventsAreNotEmptied" ON "Events";
                DROP TRIGGER "EventsAreFinal" ON "Events";
                DROP FUNCTION "JournalIsFinal"();
                """);
            migrationBuilder.DropColumn(
                name: "Hash",
                table: "Events");
        }
    }
}
