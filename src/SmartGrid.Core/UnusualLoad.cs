namespace SmartGrid.Core;

public enum UnusualKind { Less, More, Frozen }

/// <summary>A feeder that has used something else than its own past says it should have.</summary>
/// <param name="Day">The last measured day.</param>
/// <param name="Days">So many days in a row, that one included.</param>
/// <param name="Measured">kWh of that day, over the hours that were measured.</param>
/// <param name="Expected">What was forecast for the same hours before that day was known.</param>
/// <param name="Usual">The usual error of the forecast of this feeder.</param>
/// <param name="FrozenHours">Hours in a row with exactly the same value.</param>
public sealed record UnusualLoad(string Feeder, UnusualKind Kind, DateOnly Day, int Days, double Measured, double Expected, double Usual, int FrozenHours)
{
    public double Deviation => Expected > 0 ? Measured / Expected - 1 : 0;

    public string Text => Kind switch
    {
        UnusualKind.Frozen => L($"ista vrednost {FrozenHours} sati zaredom, merenje verovatno stoji"),
        UnusualKind.Less => L($"{-Deviation * 100:0}% manje od očekivanog, {Days} dana zaredom"),
        _ => L($"{Deviation * 100:0}% više od očekivanog, {Days} dana zaredom"),
    };

    public string Meaning => Kind switch
    {
        UnusualKind.Frozen => L("Proveri merenje i vezu, jer iz njega uče prognoza i gubici."),
        UnusualKind.Less => L("Moguće: deo izvoda je prebačen, veliki potrošač ne radi, ili merenje ne pokazuje sve faze."),
        _ => L("Moguće: preuzet je deo susednog izvoda, novi veliki potrošač ili neovlašćena potrošnja."),
    };
}

/// <summary>
/// Compares the last measured days with what was forecast for them without knowing them. The limit follows the usual error of each
/// feeder, so a feeder that is hard to forecast does not cry every day.
/// </summary>
public static class UnusualLoads
{
    /// <summary>Less than this is never worth a look.</summary>
    public const double Least = 0.2;
    private const double TimesUsual = 2.5;
    public const int FrozenFrom = 6;
    /// <summary>So many past days the caller has to bring.</summary>
    public const int Days = 8;

    public static IReadOnlyList<UnusualLoad> Find(LoadForecast forecast, IEnumerable<(string Feeder, LoadDay Day)> days, DateOnly today)
    {
        List<UnusualLoad> found = [];
        foreach (var g in days.Where(d => d.Day.Day < today && d.Day.Complete).GroupBy(d => d.Feeder, d => d.Day))
        {
            var known = g.DistinctBy(d => d.Day).ToDictionary(d => d.Day);
            var last = known.Values.MaxBy(d => d.Day)!;
            if (last.Day < today.AddDays(-2)) continue;
            var frozen = Frozen(last);
            if (forecast.Feeders.GetValueOrDefault(g.Key) is not { Usable: true, Check: { } check } f)
            {
                if (frozen >= FrozenFrom) found.Add(new(g.Key, UnusualKind.Frozen, last.Day, 1, last.Kw.Sum() ?? 0, 0, 0, frozen));
                continue;
            }
            var limit = Math.Max(Least, TimesUsual * check.Error);
            var (count, sign, first) = (0, 0, (Measured: 0d, Expected: 0d));
            foreach (var (day, expected) in f.Past.OrderByDescending(p => p.Day))
            {
                if (day != last.Day.AddDays(-count) || !known.TryGetValue(day, out var measured)) break;
                double used = 0, thought = 0;
                for (var h = 0; h < 24; h++) if (measured.Kw[h] is { } kw) (used, thought) = (used + kw, thought + expected[h]);
                if (thought <= 0 || Math.Abs(used / thought - 1) < limit) break;
                var now = Math.Sign(used - thought);
                if (count > 0 && now != sign) break;
                if (count == 0) (sign, first) = (now, (used, thought));
                count++;
            }
            if (frozen >= FrozenFrom) found.Add(new(g.Key, UnusualKind.Frozen, last.Day, 1, last.Kw.Sum() ?? 0, 0, check.Error, frozen));
            else if (count > 0) found.Add(new(g.Key, sign < 0 ? UnusualKind.Less : UnusualKind.More, last.Day, count, first.Measured, first.Expected, check.Error, 0));
        }
        return [.. found.OrderBy(u => u.Kind != UnusualKind.Frozen).ThenByDescending(u => u.Days).ThenByDescending(u => Math.Abs(u.Measured - u.Expected))];
    }

    /// <summary>Real consumption is never the same to a tenth of a kilowatt for hours.</summary>
    private static int Frozen(LoadDay day)
    {
        var (most, run) = (0, 0);
        for (var h = 1; h < 24; h++)
        {
            run = day.Kw[h] is { } a && day.Kw[h - 1] is { } b && a == b ? run + 1 : 0;
            most = Math.Max(most, run + (run > 0 ? 1 : 0));
        }
        return most;
    }
}
