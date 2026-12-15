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
            var failover = FailoverOptions.Read(configuration);
            services.AddSingleton(failover);
            services.AddSingleton(_ => new ControlLease(connection.ConnectionString, configuration["Node:Name"] is { Length: > 0 } name ? name : Environment.MachineName,
                configuration["Node:Location"] ?? "", failover.Lease));
            // Registered before everything else, so it stops last and gives up the right only after the last save.
            services.AddHostedService<ControlLeaseKeeper>();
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

