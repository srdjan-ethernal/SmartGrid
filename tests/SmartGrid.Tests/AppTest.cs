using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

/// <summary>A test that makes sense only on PostgreSQL.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute() => Skip = AppTest.Server is null ? "SMARTGRID_TEST_PG is not set." : null;
}

/// <summary>
/// Runs the real application against databases that exist only for one test: SQLite files, or databases on the
/// PostgreSQL server whose connection string is in the SMARTGRID_TEST_PG variable.
/// </summary>
public abstract class AppTest : IDisposable
{
    // At the start dozens of tests create their databases at once, and a connection can wait longer than the usual 15 s.
    internal static readonly string? Server = Environment.GetEnvironmentVariable("SMARTGRID_TEST_PG") is { Length: > 0 } given
        ? new NpgsqlConnectionStringBuilder(given) { Timeout = 60, CommandTimeout = 120 }.ConnectionString : null;

    private readonly string _folder = Directory.CreateTempSubdirectory("dms-test-").FullName;
    private readonly string _prefix = "dms_test_" + Guid.NewGuid().ToString("N");
    private readonly List<WebApplicationFactory<Program>> _apps = [];
    private readonly HashSet<string> _databases = [];

    /// <param name="database">Apps that get the same name share the data.</param>
    /// <param name="kestrel">A real server on real addresses, for tests about the connection itself.</param>
    protected WebApplicationFactory<Program> Start(string database = "test", Action<IWebHostBuilder>? configure = null, bool kestrel = false)
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            if (Server is null) b.UseSetting("Database:Path", FileOf(database));
            else b.UseSetting("Database:Connection", ConnectionTo(database));
            b.UseEnvironment("Development");
            // Tests that are about the code from a phone turn it on themselves.
            b.UseSetting("Security:TwoFactor", "Off");
            b.UseSetting("Scada:Rollout", "Off");
            b.UseSetting("Escalation:Watch", "Off");
            b.UseSetting("Contingency:Watch", "Off");
            b.UseSetting("Congestion:Watch", "Off");
            b.UseSetting("Energy:Watch", "Off");
            b.UseSetting("MeterCheck:Watch", "Off");
            b.UseSetting("History:Watch", "Off");
            b.UseSetting("Sky:Watch", "Off");
            b.UseSetting("VoltVar:Watch", "Off");
            b.UseSetting("Shedding:Watch", "Off");
            b.UseSetting("VoltageQuality:Watch", "Off");
            b.UseSetting("Partition:Watch", "Off");
            b.UseSetting("Gis:Watch", "Off");
            b.UseSetting("Mqtt:Watch", "Off");
            b.UseSetting("Recordings:Watch", "Off");
            b.UseSetting("Islands:Watch", "Off");
            b.UseSetting("Models:Watch", "Off");
            b.UseSetting("CustomerMessaging:Watch", "Off");
            // Nothing from a test belongs in the event log of this computer, and it may close before the last message.
            b.ConfigureLogging(l => l.ClearProviders());
            configure?.Invoke(b);
        });
        _apps.Add(app);
        if (kestrel)
        {
            app.UseKestrel();
            app.StartServer();
        }
        else _ = app.Server;
        return app;
    }

    /// <summary>For looking into the data when no app is running.</summary>
    protected DmsDb OpenDatabase(string database = "test") => Server is null
        ? new DmsDb(new DbContextOptionsBuilder<DmsDb>().UseSqlite($"Data Source={FileOf(database)}").Options)
        : new PostgresDb(new DbContextOptionsBuilder<PostgresDb>().UseNpgsql(ConnectionTo(database)).Options);

    private string FileOf(string database) => Path.Combine(_folder, database + ".db");

    protected string ConnectionTo(string database)
    {
        if (_databases.Add(database)) OnServer($"CREATE DATABASE \"{_prefix}_{database}\"");
        return new NpgsqlConnectionStringBuilder(Server) { Database = $"{_prefix}_{database}", MaxPoolSize = 10 }.ConnectionString;
    }

    /// <summary>After the apps have stopped.</summary>
    protected virtual void Cleanup() { }

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        SqliteConnection.ClearAllPools();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(_folder, recursive: true);
                break;
            }
            // Another test that clears the pools at this moment may still be closing the connections of this one.
            catch (IOException) when (attempt < 300) { Thread.Sleep(100); }
        }
        Cleanup();
        foreach (var database in _databases)
        {
            using (var pool = new NpgsqlConnection(ConnectionTo(database))) NpgsqlConnection.ClearPool(pool);
            OnServer($"DROP DATABASE \"{_prefix}_{database}\" WITH (FORCE)");
        }
    }

    private static void OnServer(string sql)
    {
        using var server = new NpgsqlConnection(Server);
        server.Open();
        using var command = new NpgsqlCommand(sql, server);
        command.ExecuteNonQuery();
    }
}
