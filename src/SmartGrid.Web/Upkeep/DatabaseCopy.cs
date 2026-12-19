using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Upkeep;

/// <summary>A copy that cannot be used, or could not be made, with the reason for people.</summary>
public sealed class CopyException(string message) : Exception(message);

/// <param name="Rows">Rows by table.</param>
/// <param name="Migration">The version of the database the copy was made from.</param>
public sealed record CopyContent(IReadOnlyDictionary<string, long> Rows, string Migration);

/// <param name="Restored">False when the copy was only read through, because no trial database could be made.</param>
/// <param name="JournalBrokenAt">The journal in the copy is as broken as the one in the database: a fault of the database, not of the copy.</param>
public sealed record CopyCheck(bool Restored, string Note, long? JournalBrokenAt = null, string? JournalHash = null);

/// <summary>
/// Writes a database into one file and makes a database out of such a file. A copy counts as good only after a
/// database was really made from it and compared with what was written.
/// </summary>
public abstract class DatabaseCopy(string connectionString)
{
    /// <summary>The database of the application itself.</summary>
    public static DatabaseCopy Of(DmsDb db) => Of(db.Database.IsNpgsql(), db.Database.GetConnectionString()!);

    public static DatabaseCopy Of(bool postgres, string connectionString) => postgres ? new PostgresCopy(connectionString) : new SqliteCopy(connectionString);

    protected string ConnectionString { get; } = connectionString;

    public abstract string Kind { get; }
    public abstract string Extension { get; }
    /// <summary>Which database it is, without anything secret.</summary>
    public abstract string Source { get; }

    /// <summary>True when one broken disk would surely take both the database and the copies.</summary>
    public virtual bool SharesDiskWith(string folder) => false;

    /// <summary>The file holds one moment, also while people work.</summary>
    public abstract Task<CopyContent> WriteAsync(string file, CancellationToken cancel);

    /// <param name="testConnection">A PostgreSQL server where the trial database is made, null for the same one.</param>
    public abstract Task<CopyCheck> CheckAsync(string file, CopyContent expected, JournalSeal seal, string? testConnection, CancellationToken cancel);

    /// <summary>Makes the configured database from the file. Never writes over an existing one.</summary>
    /// <returns>What happened to the database that was there before.</returns>
    public abstract Task<string?> RestoreAsync(string file, string note, CancellationToken cancel);

    protected static async Task<(long? BrokenAt, string? Hash)> JournalAsync(DmsDb db, JournalSeal seal, CancellationToken cancel)
    {
        // Before a new version the journal may not have all the columns yet.
        if ((await db.Database.GetPendingMigrationsAsync(cancel)).Any()) return default;
        var check = await seal.VerifyAsync(db, cancel);
        return (check.BrokenAt, check.LastHash);
    }

    /// <summary>The restored database is another one: the centre would take entries with known numbers for old ones.</summary>
    protected static async Task MarkAsync(DmsDb db, string note, CancellationToken cancel)
    {
        var (instanceKey, restoredKey, instance) = (SettingRow.Instance, SettingRow.Restored, Guid.NewGuid().ToString());
        await db.Database.ExecuteSqlAsync($"""DELETE FROM "Settings" WHERE "Key" = {instanceKey} OR "Key" = {restoredKey}""", cancel);
        await db.Database.ExecuteSqlAsync($"""INSERT INTO "Settings" ("Key", "Value") VALUES ({instanceKey}, {instance}), ({restoredKey}, {note})""", cancel);
    }

    protected static void Compare(IReadOnlyDictionary<string, long> expected, IReadOnlyDictionary<string, long> found)
    {
        foreach (var (table, rows) in expected)
            if (found.GetValueOrDefault(table, -1) is var there && there != rows)
                throw new CopyException(L($"Tabela {table} u kopiji ima {Math.Max(there, 0):N0} redova umesto {rows:N0}."));
    }
}

public sealed class SqliteCopy(string connectionString) : DatabaseCopy(connectionString)
{
    private string DatabaseFile => Path.GetFullPath(new SqliteConnectionStringBuilder(ConnectionString).DataSource);

    public override string Kind => "SQLite";
    public override string Extension => ".db";
    public override string Source => $"{Environment.MachineName}:{DatabaseFile}";

    // Elsewhere a folder of the same root may well be another disk.
    public override bool SharesDiskWith(string folder) => OperatingSystem.IsWindows()
        && string.Equals(Path.GetPathRoot(folder), Path.GetPathRoot(DatabaseFile), StringComparison.OrdinalIgnoreCase);

    public override async Task<CopyContent> WriteAsync(string file, CancellationToken cancel)
    {
        long before;
        await using (var source = await OpenAsync(DatabaseFile, SqliteOpenMode.ReadWrite, cancel))
        {
            before = await NumberAsync(source, """SELECT COALESCE(MAX("Id"), 0) FROM "Events" """, cancel);
            await using var copy = source.CreateCommand();
            (copy.CommandText, copy.CommandTimeout) = ("VACUUM INTO $file", 0);
            copy.Parameters.AddWithValue("$file", file);
            await copy.ExecuteNonQueryAsync(cancel);
        }
        await using var written = await OpenAsync(file, SqliteOpenMode.ReadOnly, cancel);
        if (await NumberAsync(written, """SELECT COALESCE(MAX("Id"), 0) FROM "Events" """, cancel) < before) throw new CopyException(L("U kopiji nedostaje kraj dnevnika."));
        return new(await CountAsync(written, cancel), await TextAsync(written, """SELECT MAX("MigrationId") FROM "__EFMigrationsHistory" """, cancel));
    }

    public override async Task<CopyCheck> CheckAsync(string file, CopyContent expected, JournalSeal seal, string? testConnection, CancellationToken cancel)
    {
        await using (var copy = await OpenAsync(file, SqliteOpenMode.ReadOnly, cancel))
        {
            if (await TextAsync(copy, "PRAGMA integrity_check", cancel) is var problem && problem != "ok") throw new CopyException(L($"Kopija je oštećena: {problem}"));
            if (await NumberAsync(copy, "SELECT COUNT(*) FROM pragma_foreign_key_check", cancel) is var broken and not 0) throw new CopyException(L($"Redova bez svog nadređenog reda u kopiji: {broken}."));
            Compare(expected.Rows, await CountAsync(copy, cancel));
        }
        await using var db = Context(file, SqliteOpenMode.ReadOnly);
        var journal = await JournalAsync(db, seal, cancel);
        return new(true, L("Kopija je otvorena kao baza i upoređena."), journal.BrokenAt, journal.Hash);
    }

    public override async Task<string?> RestoreAsync(string file, string note, CancellationToken cancel)
    {
        var target = DatabaseFile;
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        string? kept = null;
        if (File.Exists(target))
        {
            await ReleaseAsync(target, cancel);
            kept = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(target)}-pre-vracanja-{DateTime.Now:yyyyMMdd-HHmmss}{Path.GetExtension(target)}");
        }
        // Everything that may go wrong happens beside the database, which is put aside only at the end.
        var fresh = target + ".nova";
        File.Copy(file, fresh, overwrite: true);
        File.SetAttributes(fresh, FileAttributes.Normal);
        await using (var db = Context(fresh, SqliteOpenMode.ReadWrite)) await MarkAsync(db, note, cancel);
        if (kept is not null)
            foreach (var end in (string[])["-wal", "-shm", ""])
                if (File.Exists(target + end)) File.Move(target + end, kept + end);
        File.Move(fresh, target);
        // Reading does not wait for writing then. A copy is made without it.
        await using (var db = Context(target, SqliteOpenMode.ReadWrite)) await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL", cancel);
        return kept is null ? null : L($"Stara baza nije obrisana, sada je {kept}.");
    }

    /// <summary>Makes sure that nobody works with the database, and writes everything into its main file.</summary>
    private static async Task ReleaseAsync(string target, CancellationToken cancel)
    {
        try
        {
            await using var old = await OpenAsync(target, SqliteOpenMode.ReadWrite, cancel);
            await using var leave = old.CreateCommand();
            // Fails while any other connection is open.
            (leave.CommandText, leave.CommandTimeout) = ("PRAGMA journal_mode = DELETE", 2);
            await leave.ExecuteNonQueryAsync(cancel);
            leave.CommandText = "BEGIN EXCLUSIVE; COMMIT;";
            await leave.ExecuteNonQueryAsync(cancel);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            throw new CopyException(L("Aplikacija još radi sa ovom bazom. Prvo je zaustavi."));
        }
        catch (SqliteException)
        {
            // A damaged database is the usual reason for restoring. It is put aside as it is.
        }
    }

    private static DmsDb Context(string file, SqliteOpenMode mode) => new(new DbContextOptionsBuilder<DmsDb>().UseSqlite(ConnectionTo(file, mode)).Options);

    private static string ConnectionTo(string file, SqliteOpenMode mode) => new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = false }.ConnectionString;

    private static async Task<SqliteConnection> OpenAsync(string file, SqliteOpenMode mode, CancellationToken cancel)
    {
        var connection = new SqliteConnection(ConnectionTo(file, mode));
        try { await connection.OpenAsync(cancel); }
        catch { await connection.DisposeAsync(); throw; }
        return connection;
    }

    private static async Task<Dictionary<string, long>> CountAsync(SqliteConnection connection, CancellationToken cancel)
    {
        var tables = new List<string>();
        await using (var names = connection.CreateCommand())
        {
            names.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite~_%' ESCAPE '~' AND name NOT LIKE '~_~_EF%' ESCAPE '~' ORDER BY name";
            await using var reader = await names.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel)) tables.Add(reader.GetString(0));
        }
        var rows = new Dictionary<string, long>();
        foreach (var table in tables) rows[table] = await NumberAsync(connection, $"SELECT COUNT(*) FROM \"{table}\"", cancel);
        return rows;
    }

    private static async Task<long> NumberAsync(SqliteConnection connection, string sql, CancellationToken cancel) => Convert.ToInt64(await ScalarAsync(connection, sql, cancel));

    private static async Task<string> TextAsync(SqliteConnection connection, string sql, CancellationToken cancel) => Convert.ToString(await ScalarAsync(connection, sql, cancel)) ?? "";

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = connection.CreateCommand();
        (command.CommandText, command.CommandTimeout) = (sql, 0);
        return await command.ExecuteScalarAsync(cancel);
    }
}
