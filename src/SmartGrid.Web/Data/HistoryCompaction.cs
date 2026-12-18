using Microsoft.EntityFrameworkCore;

namespace SmartGrid.Web.Data;

/// <summary>
/// The trend is recorded every five minutes, which for two thousand feeders is a lot of rows a year. After <see cref="DetailDays"/> the
/// samples of each hour become one: the averages, the lowest and the highest voltage. After <see cref="KeptYears"/> the hours go too;
/// the energy of each day stays in <see cref="EnergyDayRow"/> and the load of each hour in the forecasts. Everything that reads the trend
/// averages or weighs by the step up to an hour, so it reads old hours as it read the samples.
/// </summary>
public static class HistoryCompaction
{
    public const int DetailDays = 90, KeptYears = 3;
    /// <summary>Days compacted in one go, so that a first run on years of samples does not hold the database for long.</summary>
    public const int DaysAtOnce = 31;

    /// <returns>Days compacted and rows removed.</returns>
    public static async Task<(int Days, int Removed)> RunAsync(DmsDb db, CancellationToken stop = default)
    {
        var (days, removed) = (0, 0);
        foreach (var key in await db.History.Select(h => h.ModelFingerprint).Distinct().ToListAsync(stop))
        {
            if (await db.History.Where(h => h.ModelFingerprint == key).MaxAsync(h => (DateTime?)h.Time, stop) is not { } last) continue;
            // By the time of the recording itself: a simulation runs on its own clock.
            var (detail, kept) = (last.Date.AddDays(-DetailDays), last.Date.AddYears(-KeptYears));
            removed += await db.History.Where(h => h.ModelFingerprint == key && h.Time < kept).ExecuteDeleteAsync(stop);
            while (days < DaysAtOnce)
            {
                // A day still has samples when some fall between whole hours; an hour written here is always at a whole hour.
                var first = await db.History.Where(h => h.ModelFingerprint == key && h.Time < detail && h.Time.Minute != 0).MinAsync(h => (DateTime?)h.Time, stop);
                if (first is not { } day) break;
                removed += await CompactDayAsync(db, key, day.Date, stop);
                days++;
            }
        }
        return (days, removed);
    }

    private static async Task<int> CompactDayAsync(DmsDb db, string key, DateTime day, CancellationToken stop)
    {
        var rows = await db.History.Where(h => h.ModelFingerprint == key && h.Time >= day && h.Time < day.AddDays(1)).ToListAsync(stop);
        var hours = rows.GroupBy(r => r.Time.Date.AddHours(r.Time.Hour)).Select(g => new HistoryRow
        {
            ModelFingerprint = key, Time = g.Key,
            DemandKw = g.Average(r => r.DemandKw), PvKw = g.Average(r => r.PvKw), SupplyKw = g.Average(r => r.SupplyKw), LossesKw = g.Average(r => r.LossesKw),
            MinVoltagePu = g.Min(r => r.MinVoltagePu), MaxVoltagePu = g.Max(r => r.MaxVoltagePu),
            FeederKw = Average(g.Select(r => r.FeederKw)), FeederLossesKw = Average(g.Select(r => r.FeederLossesKw)),
        }).ToList();
        await using var transaction = await db.Database.BeginTransactionAsync(stop);
        db.History.RemoveRange(rows);
        db.History.AddRange(hours);
        await db.SaveChangesAsync(stop);
        await transaction.CommitAsync(stop);
        db.ChangeTracker.Clear();
        return rows.Count - hours.Count;
    }

    /// <summary>Element by element; a feeder missing in some samples is averaged over those that have it.</summary>
    private static double[] Average(IEnumerable<double[]> values)
    {
        var list = values.Where(v => v.Length > 0).ToList();
        if (list.Count == 0) return [];
        var length = list.Max(v => v.Length);
        var (sums, counts) = (new double[length], new int[length]);
        foreach (var v in list)
            for (var i = 0; i < v.Length; i++) (sums[i], counts[i]) = (sums[i] + v[i], counts[i] + 1);
        return [.. sums.Select((s, i) => counts[i] > 0 ? s / counts[i] : 0)];
    }
}

/// <summary>Compacts the trend once a night.</summary>
public sealed class HistoryWatch(IDbContextFactory<DmsDb> factory, ILogger<HistoryWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (DateTime.Now.Hour is < 1 or > 5) continue;
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                var (days, removed) = await HistoryCompaction.RunAsync(db, stoppingToken);
                if (days > 0 || removed > 0) logger.LogInformation("Trend compacted: {Days} days, {Removed} rows fewer", days, removed);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The trend could not be compacted");
            }
        }
    }
}
