using System.Data;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Upkeep;

/// <summary>
/// All tables read in one snapshot and packed into a ZIP, in PostgreSQL's own binary form. The tables themselves are
/// made by the application's migrations when the copy is restored, so the server needs no other programs.
/// </summary>
public sealed class PostgresCopy(string connectionString) : DatabaseCopy(connectionString)
{
    private const string ContentEntry = "sadrzaj.json", Purpose = "Smart Grid DMS, proba vraćanja rezervne kopije";

    private sealed record Table(string Name, string Columns, long Rows);
    private sealed record Content(string Migration, List<Table> Tables, Dictionary<string, long> Sequences);

    private NpgsqlConnectionStringBuilder Target => new(ConnectionString);

    public override string Kind => "PostgreSQL";
    public override string Extension => ".zip";
    public override string Source => $"{Target.Host}:{Target.Port}/{Target.Database}";

    public override async Task<CopyContent> WriteAsync(string file, CancellationToken cancel)
    {
        await using var connection = await OpenAsync(ConnectionString, cancel);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancel);
        await RunAsync(connection, "SET TRANSACTION READ ONLY", cancel);
        var tables = new List<Table>();
        await using (var read = Command(connection,
            """
            SELECT c.table_name::text, string_agg(quote_ident(c.column_name), ', ' ORDER BY c.ordinal_position)
            FROM information_schema.columns c JOIN information_schema.tables t USING (table_schema, table_name)
            WHERE c.table_schema = current_schema() AND t.table_type = 'BASE TABLE' AND c.is_generated = 'NEVER' AND c.table_name <> '__EFMigrationsHistory'
            GROUP BY c.table_name ORDER BY c.table_name
            """))
        await using (var row = await read.ExecuteReaderAsync(cancel))
            while (await row.ReadAsync(cancel)) tables.Add(new(row.GetString(0), row.GetString(1), 0));

        await using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        for (var i = 0; i < tables.Count; i++)
        {
            var (name, columns, _) = tables[i];
            tables[i] = tables[i] with { Rows = await NumberAsync(connection, $"SELECT count(*) FROM {Quote(name)}", cancel) };
            await using var entry = await zip.CreateEntry(name, CompressionLevel.Fastest).OpenAsync(cancel);
            await using var data = await connection.BeginRawBinaryCopyAsync($"COPY {Quote(name)} ({columns}) TO STDOUT (FORMAT BINARY)", cancel);
            await data.CopyToAsync(entry, 1 << 16, cancel);
        }
        // Counters do not belong to the snapshot. Read last, they can only be ahead of the rows.
        var sequences = new Dictionary<string, long>();
        await using (var read = Command(connection, "SELECT sequencename::text, last_value FROM pg_sequences WHERE schemaname = current_schema() AND last_value IS NOT NULL"))
        await using (var row = await read.ExecuteReaderAsync(cancel))
            while (await row.ReadAsync(cancel)) sequences[row.GetString(0)] = row.GetInt64(1);
        await using var last = Command(connection, """SELECT max("MigrationId") FROM "__EFMigrationsHistory" """);
        var migration = (string)(await last.ExecuteScalarAsync(cancel))!;
        await using (var list = await zip.CreateEntry(ContentEntry).OpenAsync(cancel))
            await JsonSerializer.SerializeAsync(list, new Content(migration, tables, sequences), cancellationToken: cancel);
        return new(tables.ToDictionary(t => t.Name, t => t.Rows), migration);
    }

    public override async Task<CopyCheck> CheckAsync(string file, CopyContent expected, JournalSeal seal, string? testConnection, CancellationToken cancel)
    {
        var server = testConnection ?? ConnectionString;
        // Always the same name for one database, so that a trial interrupted by a power cut is cleaned up by the next one.
        var name = "dms_provera_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Source)))[..16];
        await using var control = await OpenAsync(server, cancel);
        try
        {
            await DropTrialAsync(control, name, cancel);
            await RunAsync(control, $"CREATE DATABASE {name} TEMPLATE template0", cancel);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            await ReadThroughAsync(file, cancel);
            return new(false, L("Kopija je samo pročitana. Nalog baze nema pravo da napravi probnu bazu (CREATEDB), pa vraćanje nije isprobano."));
        }
        try
        {
            await RunAsync(control, $"COMMENT ON DATABASE {name} IS '{Purpose}'", cancel);
            var trial = new NpgsqlConnectionStringBuilder(server) { Database = name, Pooling = false }.ConnectionString;
            Compare(expected.Rows, await LoadAsync(file, trial, cancel));
            await using var db = Context(trial);
            var journal = await JournalAsync(db, seal, cancel);
            return new(true, L("Kopija je vraćena u probnu bazu i upoređena."), journal.BrokenAt, journal.Hash);
        }
        finally
        {
            await DropTrialAsync(control, name, CancellationToken.None);
        }
    }

    public override async Task<string?> RestoreAsync(string file, string note, CancellationToken cancel)
    {
        var (name, created) = (Target.Database!, false);
        try
        {
            await using var connection = await OpenAsync(ConnectionString, cancel);
            if (await NumberAsync(connection, "SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema()", cancel) > 0)
                throw new CopyException(L($"Baza {name} nije prazna, a kopija se nikada ne vraća preko postojećih podataka. Upiši u Database:Connection ime nove baze i ponovi."));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            await using var server = await OpenAsync(new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres" }.ConnectionString, cancel);
            await RunAsync(server, $"CREATE DATABASE {Quote(name)} TEMPLATE template0", cancel);
            created = true;
        }
        await LoadAsync(file, ConnectionString, cancel);
        await using var db = Context(ConnectionString);
        await MarkAsync(db, note, cancel);
        // The right to control belonged to a server that worked when the copy was made.
        await db.Database.ExecuteSqlRawAsync("""UPDATE "ControlLeases" SET "ExpiresAt" = "TakenAt" """, cancel);
        return created ? L($"Napravljena je nova baza {name}.") : null;
    }

    /// <summary>Fills an empty database.</summary>
    /// <returns>Rows by table, counted in the new database.</returns>
    private static async Task<Dictionary<string, long>> LoadAsync(string file, string connectionString, CancellationToken cancel)
    {
        await using var zip = await ZipFile.OpenReadAsync(file, cancel);
        Content content;
        await using (var list = await (zip.GetEntry(ContentEntry) ?? throw new CopyException(L("Ovo nije rezervna kopija: nema spiska tabela."))).OpenAsync(cancel))
            content = (await JsonSerializer.DeserializeAsync<Content>(list, cancellationToken: cancel))!;
        await using (var db = Context(connectionString))
        {
            if (!db.Database.GetMigrations().Contains(content.Migration)) throw new CopyException(L("Kopija je iz novije verzije programa. Vrati je tom verzijom ili novijom."));
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
            await db.GetService<IMigrator>().MigrateAsync(content.Migration, cancel);
        }
        await using var connection = await OpenAsync(connectionString, cancel);
        // All of the data or none of it.
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        var rows = new Dictionary<string, long>();
        foreach (var table in await OrderAsync(connection, content.Tables, cancel))
        {
            var entry = zip.GetEntry(table.Name) ?? throw new CopyException(L($"U kopiji nedostaje tabela {table.Name}."));
            await using (var data = await entry.OpenAsync(cancel))
            await using (var into = await connection.BeginRawBinaryCopyAsync($"COPY {Quote(table.Name)} ({table.Columns}) FROM STDIN (FORMAT BINARY)", cancel))
                await data.CopyToAsync(into, 1 << 16, cancel);
            rows[table.Name] = await NumberAsync(connection, $"SELECT count(*) FROM {Quote(table.Name)}", cancel);
        }
        foreach (var (sequence, value) in content.Sequences)
        {
            await using var set = Command(connection, "SELECT setval(quote_ident(@name)::regclass, @value)");
            set.Parameters.AddWithValue("name", sequence);
            set.Parameters.AddWithValue("value", value);
            await set.ExecuteNonQueryAsync(cancel);
        }
        await transaction.CommitAsync(cancel);
        return rows;
    }

    /// <summary>Every table after those it refers to.</summary>
    private static async Task<List<Table>> OrderAsync(NpgsqlConnection connection, List<Table> tables, CancellationToken cancel)
    {
        var references = new List<(string From, string To)>();
        await using (var read = Command(connection,
            "SELECT f.relname::text, t.relname::text FROM pg_constraint c JOIN pg_class f ON f.oid = c.conrelid JOIN pg_class t ON t.oid = c.confrelid WHERE c.contype = 'f' AND c.conrelid <> c.confrelid"))
        await using (var row = await read.ExecuteReaderAsync(cancel))
            while (await row.ReadAsync(cancel)) references.Add((row.GetString(0), row.GetString(1)));
        var (ordered, waiting) = (new List<Table>(), tables.ToList());
        while (waiting.Count > 0)
        {
            var ready = waiting.Where(t => !references.Any(r => r.From == t.Name && waiting.Any(w => w.Name == r.To))).ToList();
            if (ready.Count == 0) throw new CopyException(L("Tabele u kopiji zavise jedna od druge ukrug."));
            ordered.AddRange(ready);
            waiting.RemoveAll(ready.Contains);
        }
        return ordered;
    }

    /// <summary>The ZIP checks every entry against its own checksum.</summary>
    private static async Task ReadThroughAsync(string file, CancellationToken cancel)
    {
        await using var zip = await ZipFile.OpenReadAsync(file, cancel);
        foreach (var entry in zip.Entries)
        {
            await using var data = await entry.OpenAsync(cancel);
            await data.CopyToAsync(Stream.Null, cancel);
        }
    }

    private static async Task DropTrialAsync(NpgsqlConnection control, string name, CancellationToken cancel)
    {
        await using var read = Command(control, "SELECT COALESCE(shobj_description(oid, 'pg_database'), '') FROM pg_database WHERE datname = @name");
        read.Parameters.AddWithValue("name", name);
        if (await read.ExecuteScalarAsync(cancel) is not string purpose) return;
        // Empty when a trial was cut off right after the database had been made.
        if (purpose is not ("" or Purpose)) throw new CopyException(L($"Baza {name} već postoji, a nije napravljena za probu vraćanja."));
        await RunAsync(control, $"DROP DATABASE {name} WITH (FORCE)", cancel);
    }

    private static PostgresDb Context(string connectionString) => new(new DbContextOptionsBuilder<PostgresDb>().UseNpgsql(connectionString).Options);

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql) => new(sql, connection) { CommandTimeout = 0 };

    private static async Task RunAsync(NpgsqlConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = Command(connection, sql);
        await command.ExecuteNonQueryAsync(cancel);
    }

    private static async Task<long> NumberAsync(NpgsqlConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = Command(connection, sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancel));
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancel)
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false, CommandTimeout = 0, ApplicationName = "SmartGridDms, rezervna kopija",
        }.ConnectionString);
        try { await connection.OpenAsync(cancel); }
        catch { await connection.DisposeAsync(); throw; }
        return connection;
    }
}
