using System.Data.Common;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SmartGrid.Web.Data;

/// <summary>The same data in PostgreSQL. It is a type of its own because each database needs its own migrations.</summary>
public sealed class PostgresDb(DbContextOptions<PostgresDb> options) : DmsDb(options);

public static class DatabaseSetup
{
    private sealed class PostgresFactory(IDbContextFactory<PostgresDb> inner) : IDbContextFactory<DmsDb>
    {
        public DmsDb CreateDbContext() => inner.CreateDbContext();
        public async Task<DmsDb> CreateDbContextAsync(CancellationToken cancel = default) => await inner.CreateDbContextAsync(cancel);
    }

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
            services.AddSingleton(_ => new NodeLock(connection.ConnectionString));
            services.AddHostedService<NodeLockKeeper>();
            return;
        }
        var path = Path.GetFullPath(configuration["Database:Path"] ?? "storage/dms.db", root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        services.AddDbContextFactory<DmsDb>(o => o.UseSqlite($"Data Source={path}"));
    }

    /// <summary>True when the database could not be reached or has refused, as opposed to a mistake in the program.</summary>
    public static bool IsDatabaseFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException) if (ex is DbException or SocketException) return true;
        return false;
    }
}

/// <summary>
/// Two servers must never control the same region. Whoever works with a PostgreSQL database holds a lock in it
/// for as long as it runs, and the server releases the lock by itself when the connection is gone.
/// </summary>
public sealed class NodeLock(string connectionString) : IAsyncDisposable, IDisposable
{
    private const long Number = 0x534D475249444E;
    private readonly string _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, KeepAlive = 5, ApplicationName = "SmartGridDms, brava" }.ConnectionString;
    private NpgsqlConnection? _connection;

    /// <returns>False when another server holds it.</returns>
    public async Task<bool> HoldAsync(CancellationToken cancel)
    {
        if (_connection is not null)
        {
            try
            {
                await using var ping = new NpgsqlCommand("SELECT 1", _connection);
                await ping.ExecuteScalarAsync(cancel);
                return true;
            }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is InvalidOperationException)
            {
                await DisposeAsync();
            }
        }
        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancel);
            await using var take = new NpgsqlCommand($"SELECT pg_try_advisory_lock({Number})", connection);
            if (await take.ExecuteScalarAsync(cancel) is true)
            {
                _connection = connection;
                return true;
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return false;
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (_connection is { } old) await old.DisposeAsync();
        _connection = null;
    }
}

/// <summary>Takes the lock back after the database was away, and stops the node when another one has it by then.</summary>
public sealed class NodeLockKeeper(NodeLock nodeLock, IHostApplicationLifetime lifetime, ILogger<NodeLockKeeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (await nodeLock.HoldAsync(stoppingToken)) continue;
                logger.LogCritical("Another server works with this database. Stopping, so that two of them never control the same network.");
                lifetime.StopApplication();
                return;
            }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning("The database does not answer: {Reason}", ex.Message);
            }
        }
    }
}
