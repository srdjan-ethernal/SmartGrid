using Microsoft.EntityFrameworkCore;

namespace SmartGrid.Web.Data;

/// <summary>
/// On PostgreSQL, adds the months ahead to the tables that Partitions.sql divided by month. Tables that are not divided are left
/// alone, and on SQLite it does nothing.
/// </summary>
public sealed class PartitionWatch(IDbContextFactory<DmsDb> factory, ILogger<PartitionWatch> logger) : BackgroundService
{
    public const int MonthsAhead = 3;
    public static TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>The tables that may be divided, by the column they are divided on.</summary>
    public static readonly IReadOnlyDictionary<string, string> Tables = new Dictionary<string, string>
    {
        ["History"] = "Time", ["MeterDays"] = "Day", ["StationEnergy"] = "Hour",
    };

    /// <summary>The statements that add the coming months to a divided table; existing months are skipped.</summary>
    public static IEnumerable<string> Statements(string table, DateTime now)
    {
        var month = new DateTime(now.Year, now.Month, 1);
        for (var i = 0; i <= MonthsAhead; i++, month = month.AddMonths(1))
            yield return $"CREATE TABLE IF NOT EXISTS \"{table}_{month:yyyy_MM}\" PARTITION OF \"{table}\" FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}')";
    }

    public static async Task<int> RunAsync(DmsDb db, DateTime now, CancellationToken stop = default)
    {
        if (!db.Database.IsNpgsql()) return 0;
        var divided = await db.Database.SqlQueryRaw<string>(
            "SELECT c.relname AS \"Value\" FROM pg_partitioned_table p JOIN pg_class c ON c.oid = p.partrelid").ToListAsync(stop);
        var added = 0;
        foreach (var table in divided.Where(Tables.ContainsKey))
            foreach (var statement in Statements(table, now))
                added += await db.Database.ExecuteSqlRawAsync(statement, stop) < 0 ? 0 : 1;
        return added;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                await RunAsync(db, DateTime.Now, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Usually rows of a month that has none yet in the default part; the administrator moves them, see Partitions.sql.
                logger.LogWarning(ex, "Months ahead could not be added to the divided tables");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
