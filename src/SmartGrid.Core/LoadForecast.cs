namespace SmartGrid.Core;

public enum DayKind { Working, Saturday, Holiday }

/// <summary>Days on which people in Serbia do not work, by the law on holidays. Sundays and holidays have one kind of demand.</summary>
public static class WorkCalendar
{
    public static DayKind KindOf(DateOnly day) => day.DayOfWeek == DayOfWeek.Sunday || Holiday(day) is not null ? DayKind.Holiday
        : day.DayOfWeek == DayOfWeek.Saturday ? DayKind.Saturday : DayKind.Working;

    /// <returns>Name of the holiday, or null.</returns>
    public static string? Holiday(DateOnly day)
    {
        if (Fixed(day) is { } name) return name;
        var easter = Easter(day.Year);
        if (day >= easter.AddDays(-2) && day <= easter.AddDays(1)) return L("Vaskrs");
        // When a state holiday falls on a Sunday, the first working day after it is free. This does not hold for Christmas and Easter.
        foreach (var (month, first, last) in StateHolidays)
        {
            var (from, to) = (new DateOnly(day.Year, month, first), new DateOnly(day.Year, month, last));
            if (from.DayOfWeek != DayOfWeek.Sunday && to.DayOfWeek != DayOfWeek.Sunday) continue;
            var free = to.AddDays(1);
            while (free.DayOfWeek == DayOfWeek.Sunday || Fixed(free) is not null || (free >= easter.AddDays(-2) && free <= easter.AddDays(1))) free = free.AddDays(1);
            if (free == day) return L("neradan dan zbog praznika");
        }
        return null;
    }

    private static readonly (int Month, int First, int Last)[] StateHolidays = [(1, 1, 2), (2, 15, 16), (5, 1, 2), (11, 11, 11)];

    private static string? Fixed(DateOnly day) => (day.Month, day.Day) switch
    {
        (1, 1 or 2) => L("Nova godina"),
        (1, 7) => L("Božić"),
        (2, 15 or 16) => L("Dan državnosti"),
        (5, 1 or 2) => L("Praznik rada"),
        (11, 11) => L("Dan primirja"),
        _ => null,
    };

    /// <summary>Orthodox Easter. The difference between the calendars is 13 days until the year 2100.</summary>
    public static DateOnly Easter(int year)
    {
        var d = (19 * (year % 19) + 15) % 30;
        var e = (2 * (year % 4) + 4 * (year % 7) - d + 34) % 7;
        var x = d + e + 114;
        return new DateOnly(year, x / 31, x % 31 + 1).AddDays(13);
    }
}

/// <summary>What one feeder has used by the hour. The average of hour 13 holds for the time from 13 to 14 h.</summary>
/// <param name="Kw">24 values, null where nobody knows.</param>
public sealed record LoadDay(DateOnly Day, double?[] Kw)
{
    public const int EnoughHours = 20;

    public bool Complete => Kw.Count(v => v is not null) >= EnoughHours;
}

/// <summary>What the feeders have used in one hour, by the index of the feeder.</summary>
public sealed record LoadHour(DateTime Time, double?[] Kw);

/// <summary>An hour that is still being measured. Plain data, so it survives a restart.</summary>
public sealed record OpenLoadHour(DateTime Time, double[] Sum, int[] Count);

/// <summary>How the forecast of one feeder has done on days it did not know yet.</summary>
/// <param name="Days">Days that were checked.</param>
/// <param name="Error">Sum of all misses compared with what was used. The temperature was the real one, so a forecast for a day to come is worse.</param>
/// <param name="LastWeek">The same for the simplest forecast, the same day of the week before. Null when there is nothing to compare with.</param>
/// <param name="Margin">By how much the highest demand of a day may exceed the forecast. Nine days out of ten did not exceed it more.</param>
public sealed record ForecastCheck(int Days, double Error, double? LastWeek, double Margin);

/// <summary>
/// Demand of one feeder learned from the days behind it: an average day of each kind, recent days counting more, and the
/// influence of the temperature. Plain enough that everybody can check it by hand.
/// </summary>
public sealed class FeederForecast
{
    /// <summary>Below the first one people heat and above the second one they cool. Ours, to be changed once there are real data.</summary>
    public const double HeatingBelow = 16, CoolingAbove = 22;
    public const int Window = 120, MinDays = 14, MinChecked = 7, CheckedDays = 28;
    /// <summary>A worse forecast is not used by plans.</summary>
    public const double MaxError = 0.25;
    private const double HalfLife = 14, LeastMargin = 0.05, MostMargin = 0.5;
    /// <summary>The influence of the temperature shows only when there were enough different days.</summary>
    private const int MinWeatherDays = 10;
    private const double MinSpread = 4;

    private readonly double[][] _profiles;
    private readonly double _heating, _cooling, _usualFactor;

    public int Days { get; private init; }
    /// <summary>Last day it was learned from.</summary>
    public DateOnly UpTo { get; private init; }
    public ForecastCheck? Check { get; private init; }
    /// <summary>What was forecast for the last checked days, without knowing them.</summary>
    public IReadOnlyList<(DateOnly Day, double[] Kw)> Past { get; private init; } = [];

    /// <summary>Growth of the demand for every degree below <see cref="HeatingBelow"/>, 0 when it is not known.</summary>
    public double Heating => _heating;
    public double Cooling => _cooling;

    public bool Usable => Days >= MinDays && Check is { Days: >= MinChecked, Error: <= MaxError };

    /// <summary>What the neural network expects for the last days it was checked on and for the week to come, see <see cref="Learning.ForecastNetwork"/>.</summary>
    public IReadOnlyDictionary<DateOnly, Learning.NetworkDay> Network { get; private init; } = new Dictionary<DateOnly, Learning.NetworkDay>();
    public Learning.NetworkCheck? NetworkCheck { get; private init; }
    /// <summary>The network was better here, so its values are used wherever it has them.</summary>
    public bool UsesNetwork { get; private init; }
    /// <summary>The check of the simple forecast, also when the network is used instead of it.</summary>
    public ForecastCheck? SimpleCheck { get; private init; }

    internal FeederForecast WithNetwork(IReadOnlyDictionary<DateOnly, Learning.NetworkDay> days, Learning.NetworkCheck check, bool use) => new(_profiles, _heating, _cooling, _usualFactor)
    {
        Days = Days, UpTo = UpTo, Past = Past, Network = days, NetworkCheck = check, UsesNetwork = use, SimpleCheck = Check,
        Check = use ? new(check.Days, check.Error, Check?.LastWeek, check.Margin) : Check,
    };

    /// <summary>What has to be known about a day, worked out once because every day is used many times.</summary>
    private sealed record Known(DateOnly Day, double?[] Kw, DayKind Kind, double? Celsius, double Mean);

    private FeederForecast(double[][] profiles, double heating, double cooling, double usualFactor) =>
        (_profiles, _heating, _cooling, _usualFactor) = (profiles, heating, cooling, usualFactor);

    private double Factor(double? celsius) => celsius is { } t ? Influence(t, _heating, _cooling) : _usualFactor;
    private static double Influence(double t, double heating, double cooling) => 1 + heating * Math.Max(0, HeatingBelow - t) + cooling * Math.Max(0, t - CoolingAbove);

    /// <summary>The average of one hour.</summary>
    public double HourKw(DateOnly day, int hour, IReadOnlyDictionary<DateOnly, double> temperatures) =>
        UsesNetwork && Network.TryGetValue(day, out var expected) ? expected.Kw[hour] : SimpleKw(day, hour, temperatures);

    public double SimpleKw(DateOnly day, int hour, IReadOnlyDictionary<DateOnly, double> temperatures) =>
        _profiles[(int)WorkCalendar.KindOf(day)][hour] * Factor(temperatures.TryGetValue(day, out var t) ? t : null);

    /// <summary>Between the middles of two hours the demand changes evenly.</summary>
    public double Kw(DateTime time, IReadOnlyDictionary<DateOnly, double> temperatures)
    {
        var at = time.AddMinutes(-30);
        var (next, part) = (at.AddHours(1), at.TimeOfDay.TotalHours - at.Hour);
        return HourKw(DateOnly.FromDateTime(at), at.Hour, temperatures) * (1 - part) + HourKw(DateOnly.FromDateTime(next), next.Hour, temperatures) * part;
    }

    /// <param name="days">Days of one feeder in any order, at most one record for a day.</param>
    /// <param name="temperatures">Average temperature by day, as far as it is known.</param>
    /// <returns>Null when there is no complete day.</returns>
    public static FeederForecast? Learn(IEnumerable<LoadDay> days, IReadOnlyDictionary<DateOnly, double> temperatures)
    {
        var known = days.Where(d => d.Complete).OrderBy(d => d.Day).Select(d =>
            new Known(d.Day, d.Kw, WorkCalendar.KindOf(d.Day), temperatures.TryGetValue(d.Day, out var t) ? t : null, d.Kw.Average() ?? 0)).ToList();
        if (known.Count == 0) return null;
        known.RemoveAll(d => d.Day <= known[^1].Day.AddDays(-Window));
        var model = Fit(known, known.Count);
        var (check, past) = Verify(known);
        return new(model._profiles, model._heating, model._cooling, model._usualFactor) { Days = known.Count, UpTo = known[^1].Day, Check = check, Past = past };
    }

    private static (ForecastCheck?, IReadOnlyList<(DateOnly, double[])>) Verify(List<Known> days)
    {
        var byDay = days.ToDictionary(d => d.Day);
        double missed = 0, used = 0, missedLast = 0, usedLast = 0;
        var (peaks, past) = (new List<double>(), new List<(DateOnly, double[])>());
        for (var i = Math.Max(MinDays, days.Count - CheckedDays); i < days.Count; i++)
        {
            var day = days[i];
            var before = Fit(days, i);
            var factor = before.Factor(day.Celsius);
            double[] forecast = [.. before._profiles[(int)day.Kind].Select(kw => kw * factor)];
            past.Add((day.Day, forecast));
            double highest = 0, expected = 0;
            for (var h = 0; h < 24; h++)
            {
                if (day.Kw[h] is not { } kw) continue;
                missed += Math.Abs(forecast[h] - kw);
                used += kw;
                (highest, expected) = (Math.Max(highest, kw), Math.Max(expected, forecast[h]));
                if (!byDay.TryGetValue(day.Day.AddDays(-7), out var week) || week.Kw[h] is not { } last) continue;
                missedLast += Math.Abs(last - kw);
                usedLast += kw;
            }
            if (expected > 0) peaks.Add(highest / expected - 1);
        }
        if (peaks.Count == 0 || used <= 0) return (null, past);
        peaks.Sort();
        var margin = peaks[Math.Min(peaks.Count - 1, (int)Math.Ceiling(0.9 * peaks.Count) - 1)];
        return (new(peaks.Count, missed / used, usedLast > 0 ? missedLast / usedLast : null, Math.Clamp(margin, LeastMargin, MostMargin)), [.. past.TakeLast(7)]);
    }

    /// <param name="count">So many of the first days.</param>
    private static FeederForecast Fit(List<Known> days, int count)
    {
        var (heating, cooling) = Weather(days, count);
        var (last, weather) = (days[count - 1].Day, heating > 0 || cooling > 0);
        double Weight(Known d) => Math.Pow(0.5, (last.DayNumber - d.Day.DayNumber) / HalfLife);

        double factors = 0, weights = 0;
        // With a known influence, a day without a temperature would only blur the others.
        var parts = days.Take(count).Where(d => !weather || d.Celsius is not null).Select(d => (Day: d, d.Kind, Weight: Weight(d),
            Factor: weather ? Influence(d.Celsius!.Value, heating, cooling) : 1)).ToList();
        foreach (var p in parts) (factors, weights) = (factors + p.Factor * p.Weight, weights + p.Weight);

        double[]? Average(Func<DayKind, bool> kinds, int least)
        {
            var same = parts.Where(p => kinds(p.Kind)).ToList();
            if (same.Count < least) return null;
            var profile = new double[24];
            for (var h = 0; h < 24; h++)
            {
                double sum = 0, weight = 0;
                foreach (var p in same)
                    if (p.Day.Kw[h] is { } kw) (sum, weight) = (sum + kw / p.Factor * p.Weight, weight + p.Weight);
                if (weight == 0) return null;
                profile[h] = sum / weight;
            }
            return profile;
        }

        var all = Average(_ => true, 1) ?? Flat();
        var working = Average(k => k == DayKind.Working, 2) ?? all;
        // Saturday and Sunday are more like each other than like a working day.
        var free = Average(k => k != DayKind.Working, 1) ?? working;
        return new([working, Average(k => k == DayKind.Saturday, 2) ?? free, Average(k => k == DayKind.Holiday, 2) ?? free], heating, cooling, weights > 0 ? factors / weights : 1);

        double[] Flat() => [.. Enumerable.Repeat(days.Take(count).Average(d => d.Mean), 24)];
    }

    /// <summary>Least squares over the averages of the days: one level for every kind of day plus a part for every degree of heating and cooling.</summary>
    private static (double Heating, double Cooling) Weather(List<Known> days, int count)
    {
        var points = days.Take(count).Where(d => d.Celsius is not null).Select(d =>
            (Kind: (int)d.Kind, Cold: Math.Max(0, HeatingBelow - d.Celsius!.Value), Warm: Math.Max(0, d.Celsius!.Value - CoolingAbove), Kw: d.Mean)).ToList();
        if (points.Count < MinWeatherDays) return (0, 0);
        var useCold = points.Max(p => p.Cold) - points.Min(p => p.Cold) >= MinSpread;
        var useWarm = points.Max(p => p.Warm) - points.Min(p => p.Warm) >= MinSpread;
        while (useCold || useWarm)
        {
            var x = Solve(points, useCold, useWarm);
            var level = points.Average(p => x[p.Kind]);
            if (level <= 0) return (0, 0);
            // Less demand in a colder day says something else has changed, not that people heat less.
            if (useCold && x[3] <= 0) { useCold = false; continue; }
            if (useWarm && x[4] <= 0) { useWarm = false; continue; }
            return (x[3] / level, x[4] / level);
        }
        return (0, 0);
    }

    /// <returns>The level of every kind of day, then the parts for a degree of cold and of warmth.</returns>
    private static double[] Solve(List<(int Kind, double Cold, double Warm, double Kw)> points, bool cold, bool warm)
    {
        const int N = 5;
        var a = new double[N, N + 1];
        Span<double> row = stackalloc double[N];
        foreach (var p in points)
        {
            row.Clear();
            (row[p.Kind], row[3], row[4]) = (1, cold ? p.Cold : 0, warm ? p.Warm : 0);
            for (var i = 0; i < N; i++)
            {
                if (row[i] == 0) continue;
                for (var j = 0; j < N; j++) a[i, j] += row[i] * row[j];
                a[i, N] += row[i] * p.Kw;
            }
        }
        for (var i = 0; i < N; i++)
        {
            // Nothing is known about this one: it stays 0 and takes no part.
            if (a[i, i] < 1e-9) { for (var j = 0; j <= N; j++) a[i, j] = 0; a[i, i] = 1; continue; }
            for (var k = i + 1; k < N; k++)
            {
                var f = a[k, i] / a[i, i];
                for (var j = i; j <= N; j++) a[k, j] -= f * a[i, j];
            }
        }
        var x = new double[N];
        for (var i = N - 1; i >= 0; i--)
        {
            var sum = a[i, N];
            for (var j = i + 1; j < N; j++) sum -= a[i, j] * x[j];
            x[i] = sum / a[i, i];
        }
        return x;
    }
}

/// <summary>Forecasts of all feeders that have been measured, with the temperatures they rest on. Never modified.</summary>
/// <param name="feeders">By the identifier of the feeder, so that a change of the network does not mix them up.</param>
public sealed class LoadForecast(IReadOnlyDictionary<string, FeederForecast> feeders, IReadOnlyDictionary<DateOnly, double> temperatures)
{
    /// <summary>Later than this after the last measured day the season is a different one.</summary>
    public const int MaxAhead = 28;

    public IReadOnlyDictionary<string, FeederForecast> Feeders => feeders;
    public IReadOnlyDictionary<DateOnly, double> Temperatures => temperatures;

    /// <summary>Uses nothing but its input, so it may run beside everything else.</summary>
    public static LoadForecast Learn(IEnumerable<(string Feeder, LoadDay Day)> days, IReadOnlyDictionary<DateOnly, double> temperatures)
    {
        var learned = days.GroupBy(d => d.Feeder, d => d.Day).AsParallel()
            .Select(g => (g.Key, Forecast: FeederForecast.Learn(g, temperatures))).Where(x => x.Forecast is not null).ToList();
        return new(learned.ToDictionary(x => x.Key, x => x.Forecast!), temperatures);
    }
}

/// <summary>On what the demand in a calculation rests.</summary>
/// <param name="Forecast">Feeders with a forecast from measurements.</param>
/// <param name="Feeders">All feeders concerned. The others use the usual curves.</param>
public sealed record DemandBasis(int Forecast, int Feeders);

/// <summary>
/// What the stations are expected to use. A feeder with a good forecast uses it, shared among its stations as the usual curves
/// would share it. Every other feeder uses the usual curves, corrected by what is measured now.
/// </summary>
public sealed class DemandOutlook
{
    /// <summary>The usual curves repeat every day, so a longer period has no other peak.</summary>
    private static readonly TimeSpan UsualDay = TimeSpan.FromHours(24);
    private static readonly TimeSpan Longest = TimeSpan.FromDays(14);
    /// <summary>For so long the measured demand is expected to stay above the forecast when it is above it now.</summary>
    private static readonly TimeSpan Lasting = TimeSpan.FromHours(4);
    private const double MostRaise = 3;

    private readonly GridModel _model;
    private readonly double[]? _scale;
    private readonly DateTime _now;
    private readonly Map? _map;
    private readonly double[] _raise = [];

    /// <summary>The forecast laid over one network.</summary>
    internal sealed class Map
    {
        public readonly LoadForecast Source;
        /// <summary>By station, the feeder that supplies it in the normal state, -1 when there is none.</summary>
        public readonly int[] FeederOf;
        public readonly FeederForecast?[] Forecasts;
        private readonly double[,] _peaks;

        public Map(GridModel model, int[] feederOf, LoadForecast source)
        {
            (Source, FeederOf) = (source, feederOf);
            Forecasts = [.. model.Feeders.Select(f => source.Feeders.TryGetValue(f.Id, out var x) && x.Usable ? x : null)];
            _peaks = new double[model.Feeders.Count, Enum.GetValues<LoadProfile>().Length];
            foreach (var b in model.Buses) if (feederOf[b.Index] is >= 0 and var f) _peaks[f, (int)b.Profile] += b.PeakKw;
        }

        public double UsualKw(int feeder, DateTime time)
        {
            double sum = 0;
            for (var p = 0; p < _peaks.GetLength(1); p++) if (_peaks[feeder, p] > 0) sum += _peaks[feeder, p] * Demand.Factor((LoadProfile)p, time);
            return sum;
        }

        /// <summary>The forecast compared with the usual curves, null where there is none for that time.</summary>
        public double? Share(int feeder, DateTime time) => feeder >= 0 && Forecasts[feeder] is { } forecast
            && DateOnly.FromDateTime(time) <= forecast.UpTo.AddDays(LoadForecast.MaxAhead) && UsualKw(feeder, time) is > 0 and var usual
                ? forecast.Kw(time, Source.Temperatures) / usual : null;
    }

    /// <param name="scale">By station, how much more than usual it draws now. Null for the usual demand.</param>
    /// <param name="present">By station, what it draws now.</param>
    internal DemandOutlook(GridModel model, DateTime now, double[]? scale, Map? map, double[] present)
    {
        (_model, _now, _scale, _map) = (model, now, (double[]?)scale?.Clone(), map);
        if (map is null) return;
        _raise = new double[model.Feeders.Count];
        foreach (var b in model.Buses) if (map.FeederOf[b.Index] is >= 0 and var f) _raise[f] += present[b.Index];
        for (var f = 0; f < _raise.Length; f++)
            _raise[f] = map.Forecasts[f]?.Kw(now, map.Source.Temperatures) is > 0 and var kw ? Math.Clamp(_raise[f] / kw, 1, MostRaise) : 1;
    }

    /// <summary>For one calculation beside the engine, which keeps the forecast laid over its network.</summary>
    public static DemandOutlook For(GridModel model, DateTime now, double[]? scale, LoadForecast? forecast, double[] present)
    {
        var normal = Topology.Trace(model, model.NormalState());
        return new(model, now, scale, forecast is null ? null : new(model, [.. model.Buses.Select(b => normal.NodeFeeder[b.Index])], forecast), present);
    }

    /// <summary>The most likely demand of a station.</summary>
    public double Kw(Bus b, DateTime time) => b.PeakKw * Demand.Factor(b.Profile, time)
        * (_map?.Share(_map.FeederOf[b.Index], time) ?? _scale?[b.Index] ?? 1);

    /// <summary>The same for all stations at many moments, calculated for a whole feeder at once. First the station, then the moment.</summary>
    internal double[][] Series(IReadOnlyList<DateTime> times)
    {
        var profiles = Enum.GetValues<LoadProfile>().Select(p => times.Select(t => Demand.Factor(p, t)).ToArray()).ToArray();
        var shares = _map is null ? [] : _map.Forecasts.Select((f, i) => f is null ? null : times.Select(t => _map.Share(i, t)).ToArray()).ToArray();
        return [.. _model.Buses.Select(b =>
        {
            var share = _map?.FeederOf[b.Index] is >= 0 and var f ? shares[f] : null;
            var kw = new double[times.Count];
            for (var i = 0; i < kw.Length; i++) kw[i] = b.PeakKw * profiles[(int)b.Profile][i] * (share?[i] ?? _scale?[b.Index] ?? 1);
            return kw;
        })];
    }

    /// <summary>
    /// Highest demand that has to be reckoned with. A forecast is raised by its own margin or by what is measured above it
    /// now, and the usual demand by what is measured above it. PV is left out, see <see cref="Demand.ForecastPeak"/>.
    /// </summary>
    public BusLoads Peak(DateTime from, TimeSpan horizon)
    {
        var loads = Demand.ForecastPeak(_model, from, horizon > UsualDay ? UsualDay : horizon);
        var (kw, kvar) = (loads.Kw, loads.Kvar);
        if (_scale is not null)
            for (var i = 0; i < kw.Length; i++) (kw[i], kvar[i]) = (kw[i] * Math.Max(1, _scale[i]), kvar[i] * Math.Max(1, _scale[i]));
        if (_map is null) return loads;

        var times = Times(from, horizon > Longest ? Longest : horizon);
        var feeders = _map.Forecasts.Length;
        var highest = new double?[kw.Length];
        foreach (var time in times)
        {
            var shares = new double?[feeders];
            for (var f = 0; f < feeders; f++)
                if (_map.Share(f, time) is { } share)
                    shares[f] = share * Math.Max(1 + _map.Forecasts[f]!.Check!.Margin, time <= _now + Lasting ? _raise[f] : 1);
            foreach (var b in _model.Buses)
            {
                if (_map.FeederOf[b.Index] is not (>= 0 and var f) || _map.Forecasts[f] is null) continue;
                // A long job may reach beyond the forecast. From there on the usual demand counts.
                var value = shares[f] is { } share ? b.PeakKw * Demand.Factor(b.Profile, time) * share : loads.Kw[b.Index];
                if (highest[b.Index] is not { } old || value > old) highest[b.Index] = value;
            }
        }
        foreach (var b in _model.Buses)
            if (highest[b.Index] is { } value) (kw[b.Index], kvar[b.Index]) = (value, value * Math.Tan(Math.Acos(b.PowerFactor)));
        return loads;
    }

    /// <summary>Both the forecast and the usual curves have their highest values at full and half hours.</summary>
    private static List<DateTime> Times(DateTime from, TimeSpan horizon)
    {
        var (to, step) = (from + horizon, TimeSpan.FromMinutes(30));
        List<DateTime> times = [from];
        for (var t = new DateTime(from.Ticks - from.Ticks % step.Ticks, from.Kind) + step; t < to; t += step) times.Add(t);
        times.Add(to);
        return times;
    }

    /// <returns>Null when no feeder in the network has a forecast, so that there is nothing to tell.</returns>
    public DemandBasis? Basis(IEnumerable<int> feeders)
    {
        if (_map is null || _map.Forecasts.All(f => f is null)) return null;
        var concerned = feeders.Where(f => f >= 0).ToHashSet();
        return new(concerned.Count(f => _map.Forecasts[f] is not null), concerned.Count);
    }
}
