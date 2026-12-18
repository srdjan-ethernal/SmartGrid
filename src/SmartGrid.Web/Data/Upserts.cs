using Microsoft.EntityFrameworkCore;

namespace SmartGrid.Web.Data;

/// <summary>
/// Adds many rows at once, or changes them when they are already there. Written for SQLite and PostgreSQL alike: both know
/// INSERT … ON CONFLICT. Much faster than tracking every row in the context when a call brings a hundred thousand of them.
/// </summary>
public static class Upserts
{
    /// <summary>
    /// Parameters in one statement. Both databases allow far more, but SQLite finds every parameter by its name among all of them,
    /// so the time grows with the square of their number: 30 000 in one statement took longer than tracking the rows.
    /// </summary>
    private const int MostParameters = 1_000;

    /// <param name="update">The SET part, for example <c>"Kwh" = "T"."Kwh" + excluded."Kwh"</c>.</param>
    public static async Task RunAsync(DmsDb db, string table, string[] columns, string[] key, string update, IEnumerable<object[]> rows)
    {
        var head = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ";
        var tail = $" ON CONFLICT ({string.Join(", ", key.Select(c => $"\"{c}\""))}) DO UPDATE SET {update}";
        foreach (var chunk in rows.Chunk(MostParameters / columns.Length))
        {
            var values = new List<object>(chunk.Length * columns.Length);
            var text = new System.Text.StringBuilder(head);
            for (var r = 0; r < chunk.Length; r++)
            {
                text.Append(r == 0 ? "(" : ", (");
                for (var c = 0; c < columns.Length; c++)
                {
                    text.Append(c == 0 ? "{" : ", {").Append(values.Count).Append('}');
                    // Local time everywhere; PostgreSQL keeps it as a timestamp without a zone, as the model does.
                    values.Add(chunk[r][c] is DateTime t ? DateTime.SpecifyKind(t, DateTimeKind.Unspecified) : chunk[r][c]);
                }
                text.Append(')');
            }
            await db.Database.ExecuteSqlRawAsync(text.Append(tail).ToString(), values);
        }
    }
}
