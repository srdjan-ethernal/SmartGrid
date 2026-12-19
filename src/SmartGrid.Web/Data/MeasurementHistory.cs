using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum HistoryMeasure { Demand, Solar, Supply, Losses, MinVoltage, MaxVoltage, Power }

/// <param name="Element">Empty for the whole network, otherwise "f:" and the feeder or "s:" and the substation.</param>
public sealed record HistoryQuery(string Element, HistoryMeasure Measure, DateTime Day, int Days, int CompareDays);

/// <summary>A series on one time axis. NaN where nothing was recorded.</summary>
public sealed record HistorySeries(string Name, double[] Values)
{
    public double? Average => Values.Where(double.IsFinite).DefaultIfEmpty(double.NaN).Average() is var a && double.IsFinite(a) ? a : null;
    public double? Max => Values.Where(double.IsFinite).DefaultIfEmpty(double.NaN).Max() is var a && double.IsFinite(a) ? a : null;
    public double? Min => Values.Where(double.IsFinite).DefaultIfEmpty(double.NaN).Min() is var a && double.IsFinite(a) ? a : null;
    public int Known => Values.Count(double.IsFinite);
}

/// <param name="Bucket">One point of the chart stands for so much time: the average of the samples in it.</param>
public sealed record HistoryView(IReadOnlyList<DateTime> Times, HistorySeries Now, HistorySeries? Before, TimeSpan Bucket, string Unit, string Format, bool Energy)
{
    /// <summary>Energy in MWh of a series of power in MW, from the known points only.</summary>
    public double? Mwh(HistorySeries s) => Energy && s.Known > 0 ? s.Values.Where(double.IsFinite).Sum() * Bucket.TotalHours : null;
}

/// <summary>
/// Trends of the network that the system records every five minutes in the grid's time, kept for good. They belong to
/// one network model: after a change of the network the history starts again.
/// </summary>
public sealed class MeasurementHistory(AccessGuard guard, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MaxDays = 31;

    public static string Text(HistoryMeasure m) => m switch
    {
        HistoryMeasure.Demand => L("Potrošnja"),
        HistoryMeasure.Solar => L("Solarna proizvodnja"),
        HistoryMeasure.Supply => L("Preuzeto iz višeg napona"),
        HistoryMeasure.Losses => L("Gubici"),
        HistoryMeasure.MinVoltage => L("Najniži napon"),
        HistoryMeasure.MaxVoltage => L("Najviši napon"),
        _ => L("Snaga"),
    };

    public static bool IsVoltage(HistoryMeasure m) => m is HistoryMeasure.MinVoltage or HistoryMeasure.MaxVoltage;

    public async Task<HistoryView?> ViewAsync(HistoryQuery q)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var model = engine.Model;
        var days = Math.Clamp(q.Days, 1, MaxDays);
        var bucket = days == 1 ? TimeSpan.FromMinutes(5) : days <= 7 ? TimeSpan.FromHours(1) : TimeSpan.FromHours(3);
        var from = q.Day.Date.AddDays(1 - days);
        var to = q.Day.Date.AddDays(1);
        var times = new List<DateTime>();
        for (var t = from; t < to; t += bucket) times.Add(t);

        Func<HistoryRow, double>? pick = Pick(model, q);
        if (pick is null) return null;
        var key = MeterReadings.HistoryKey(engine);
        await using var db = await factory.CreateDbContextAsync();
        async Task<double[]> SeriesAsync(TimeSpan shift)
        {
            var (start, end) = (from - shift, to - shift);
            var rows = await db.History.AsNoTracking().Where(h => h.ModelFingerprint == key && h.Time >= start && h.Time < end).OrderBy(h => h.Time).ToListAsync();
            var sums = new double[times.Count];
            var counts = new int[times.Count];
            foreach (var row in rows)
            {
                var i = (int)((row.Time + shift - from) / bucket);
                if (i < 0 || i >= times.Count) continue;
                var v = pick(row);
                if (!double.IsFinite(v)) continue;
                sums[i] += v;
                counts[i]++;
            }
            return [.. sums.Select((s, i) => counts[i] == 0 ? double.NaN : s / counts[i])];
        }

        var now = await SeriesAsync(TimeSpan.Zero);
        var period = days == 1 ? $"{ShowDay(from)}" : $"{ShowShort(from)}–{ShowDay(to.AddDays(-1))}";
        HistorySeries? before = null;
        if (q.CompareDays > 0)
        {
            var shift = TimeSpan.FromDays(q.CompareDays);
            var earlier = days == 1 ? $"{ShowDay(from - shift)}" : $"{ShowShort(from - shift)}–{ShowDay(to.AddDays(-1) - shift)}";
            before = new(earlier, await SeriesAsync(shift));
        }
        var voltage = IsVoltage(q.Measure);
        var scale = voltage ? (model.IsSingleVoltage ? model.NominalKv : 100) : 1;
        double[] Scaled(double[] v) => [.. v.Select(x => x * scale)];
        return new(times, new(period, Scaled(now)), before is null ? null : before with { Values = Scaled(before.Values) }, bucket,
            voltage ? (model.IsSingleVoltage ? "kV" : "%") : "MW", "0.00", !voltage);
    }

    /// <summary>What one recorded sample says about the chosen element, in MW or in per unit.</summary>
    private static Func<HistoryRow, double>? Pick(GridModel model, HistoryQuery q)
    {
        if (q.Element.StartsWith("f:", StringComparison.Ordinal))
        {
            var feeder = model.Feeders.FirstOrDefault(f => f.Id == q.Element[2..]);
            return feeder is null ? null : h => feeder.Index < h.FeederKw.Length ? h.FeederKw[feeder.Index] / 1000 : double.NaN;
        }
        if (q.Element.StartsWith("s:", StringComparison.Ordinal))
        {
            var substation = model.Substations.FirstOrDefault(s => s.Name == q.Element[2..]);
            if (substation is null) return null;
            // By the feeders that start in it; a feeder supplied from elsewhere for a while still counts here.
            var feeders = model.Feeders.Where(f => model.Switches[f.HeadSwitch].Bus == substation.Bus).Select(f => f.Index).ToArray();
            return h => feeders.Where(i => i < h.FeederKw.Length).Sum(i => h.FeederKw[i]) / 1000;
        }
        return q.Measure switch
        {
            HistoryMeasure.Demand => h => h.DemandKw / 1000,
            HistoryMeasure.Solar => h => h.PvKw / 1000,
            HistoryMeasure.Supply => h => h.SupplyKw / 1000,
            HistoryMeasure.Losses => h => h.LossesKw / 1000,
            HistoryMeasure.MinVoltage => h => h.MinVoltagePu,
            HistoryMeasure.MaxVoltage => h => h.MaxVoltagePu,
            _ => h => h.SupplyKw / 1000,
        };
    }

    /// <summary>The first and the last day with records, so that the page offers only those.</summary>
    public async Task<(DateTime First, DateTime Last)?> RangeAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var key = MeterReadings.HistoryKey(engine);
        await using var db = await factory.CreateDbContextAsync();
        var rows = db.History.Where(h => h.ModelFingerprint == key);
        if (!await rows.AnyAsync()) return null;
        return (await rows.MinAsync(h => h.Time), await rows.MaxAsync(h => h.Time));
    }
}
