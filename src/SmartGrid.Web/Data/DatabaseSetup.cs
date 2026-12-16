using System.Data.Common;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SmartGrid.Web.Data;

/// <summary>The same data in PostgreSQL. It is a type of its own because each database needs its own migrations.</summary>
public sealed class PostgresDb(DbContextOptions<PostgresDb> options) : DmsDb(options);

public static class DatabaseSetup
{
    /// <summary>How long the host waits for browsers and requests when the server stops.</summary>
    public static readonly TimeSpan GoodBye = TimeSpan.FromSeconds(5);
    /// <summary>How long each of the last writes may take after that, whatever the host says.</summary>
    internal static readonly TimeSpan LastWords = TimeSpan.FromSeconds(10);

    private sealed class PostgresFactory(IDbContextFactory<PostgresDb> inner) : IDbContextFactory<DmsDb>
    {
        public DmsDb CreateDbContext() => inner.CreateDbContext();
        public async Task<DmsDb> CreateDbContextAsync(CancellationToken cancel = default) => await inner.CreateDbContextAsync(cancel);
    }

    /// <summary>
    /// Keeps one connection open while the application runs. Otherwise there would be moments without any, when a database
    /// could be put in place of the one in use.
    /// </summary>
    private sealed class SqliteInUse(string path) : IHostedService
    {
        private readonly SqliteConnection _connection = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);

        public async Task StartAsync(CancellationToken cancel)
        {
            await _connection.OpenAsync(cancel);
            await using var read = _connection.CreateCommand();
            read.CommandText = "SELECT COUNT(*) FROM sqlite_master"; // only then does it count as used
            await read.ExecuteScalarAsync(cancel);
        }

        public async Task StopAsync(CancellationToken cancel) => await _connection.DisposeAsync();
    }

    /// <summary>The database from the settings, for work without the application.</summary>
    public static (bool Postgres, string Connection) Target(IConfiguration configuration, string root) =>
        configuration["Database:Connection"] is { Length: > 0 } text ? (true, text) : (false, $"Data Source={SqliteFile(configuration, root)}");

    private static string SqliteFile(IConfiguration configuration, string root) => Path.GetFullPath(configuration["Database:Path"] ?? "storage/dms.db", root);

    /// <summary>PostgreSQL when <c>Database:Connection</c> is given, otherwise a SQLite file.</summary>
    public static void AddDmsDatabase(this IServiceCollection services, IConfiguration configuration, string root)
    {
        if (configuration["Database:Connection"] is { Length: > 0 } text)
        {
            var connection = new NpgsqlConnectionStringBuilder(text);
            // A dispatcher must learn soon that the database does not answer.
            if (!text.Contains("Timeout", StringComparison.OrdinalIgnoreCase)) (connection.Timeout, connection.CommandTimeout) = (5, 15);
            services.AddDbContextFactory<PostgresDb>(o => o.UseNpgsql(connection.ConnectionString));
            services.AddSingleton<IDbContextFactory<DmsDb>, PostgresFactory>();
            services.AddScoped<DmsDb>(p => p.GetRequiredService<PostgresDb>());
            var failover = FailoverOptions.Read(configuration);
            services.AddSingleton(failover);
            services.AddSingleton(_ => new ControlLease(connection.ConnectionString, configuration["Node:Name"] is { Length: > 0 } name ? name : Environment.MachineName,
                configuration["Node:Location"] ?? "", failover.Lease));
            // Registered before everything else, so it stops last and gives up the right only after the last save.
            services.AddHostedService<ControlLeaseKeeper>();
            if (SiteOptions.Read(configuration) is { } site)
            {
                services.AddSingleton(p => new SecondSite(site, p.GetRequiredService<ControlLease>(), connection.ConnectionString));
                services.AddHostedService<SiteWatch>();
            }
            return;
        }
        var path = SqliteFile(configuration, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        services.AddDbContextFactory<DmsDb>(o => o.UseSqlite($"Data Source={path}"));
        services.AddHostedService(_ => new SqliteInUse(path));
    }

    /// <summary>True when the database could not be reached or has refused, as opposed to a mistake in the program.</summary>
    public static bool IsDatabaseFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException) if (ex is DbException or SocketException) return true;
        return false;
    }
}

