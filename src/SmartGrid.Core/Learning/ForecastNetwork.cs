namespace SmartGrid.Core.Learning;

/// <summary>What the network expects of one day of a feeder, by the hour.</summary>
/// <param name="Low">Nine hours out of ten should be above it, and as many below <paramref name="High"/>.</param>
public sealed record NetworkDay(double[] Low, double[] Kw, double[] High);

/// <summary>How the network has done on the last days, which it did not know.</summary>
/// <param name="Error">As in <see cref="ForecastCheck"/>.</param>
/// <param name="Inside">Part of the hours that fell between the low and the high value. It should be about 0.8.</param>
public sealed record NetworkCheck(int Days, double Error, double Margin, double Inside);

/// <summary>
/// One network learns the demand of all feeders together, from what the simple forecast expects, the same day of the weeks before, the last
/// days and the temperature. It gives a range, not only a number. It is used only on a feeder where it was clearly better than the
/// simple forecast on days that neither of them knew.
/// </summary>
public static class ForecastNetwork
{
    public const string Name = "forecast";
    /// <summary>With fewer days there is nothing to check it on.</summary>
    public const int MinDays = 49, Checked = 21, Ahead = 7;
    /// <summary>It must be better by at least this part to be used.</summary>
    public const double Better = 0.03;
    private const int Features = 20, MostExamples = 60_000, Epochs = 10;
    private static readonly double[] Quantiles = [0.1, 0.5, 0.9];
    private static readonly IReadOnlyList<LayerShape> Shape = [new("dense", Features, 40), new("dense", 40, 20), new("dense", 20, 3)];

    private sealed class Series(string feeder, DateOnly first, double?[][] kw, double[] celsius)
    {
        public string Feeder => feeder;
        public DateOnly First => first;
        public int Days => kw.Length;
        public double Celsius(int d) => d >= 0 && d < celsius.Length ? celsius[d] : double.NaN;
        public double? Kw(int d, int h) => d >= 0 && d < kw.Length ? kw[d][h] : null;
        public DayKind Kind(int d) => WorkCalendar.KindOf(first.AddDays(d));

        /// <summary>What is known at the end of day <paramref name="known"/> about hour <paramref name="h"/> of a later day. Null when too little is.</summary>
        public (float[] X, double Level, double Base)? See(int day, int h, int known)
        {
            double sum = 0; var n = 0;
            for (var d = Math.Max(0, known - 13); d <= known; d++) for (var k = 0; k < 24; k++) if (Kw(d, k) is { } v) (sum, n) = (sum + v, n + 1);
            if (n < 5 * 24 || sum <= 0) return null;
            var level = sum / n;
            double? Same(int back) => day - back <= known ? Kw(day - back, h) : null;
            // The usual hour of such a day: the last four of the same kind.
            var (kind, same, count) = (Kind(day), 0.0, 0);
            for (var d = known; d >= 0 && count < 4 && d > known - 36; d--) if (Kind(d) == kind && Kw(d, h) is { } v) (same, count) = (same + v, count + 1);
            var usual = count > 0 ? same / count / level : (Same(7) ?? level) / level;
            var week = (Same(7) ?? usual * level) / level;
            var weeks = (Same(14) ?? week * level) / level;
            double last = 0; var lasts = 0;
            for (var d = known; d > known - 3; d--) if (Kw(d, h) is { } v) (last, lasts) = (last + v, lasts + 1);
            var recent = lasts > 0 ? last / lasts / level : usual;
            double whole = 0; var hours = 0;
            for (var k = 0; k < 24; k++) if (Kw(known, k) is { } v) (whole, hours) = (whole + v, hours + 1);
            var yesterday = hours > 0 ? whole / hours / level : 1;
            var t = Celsius(day);
            var have = double.IsFinite(t);
            double Cold(double c) => Math.Max(0, FeederForecast.HeatingBelow - c) / 10;
            double Warm(double c) => Math.Max(0, c - FeederForecast.CoolingAbove) / 10;
            double cold = 0, warm = 0; var days = 0;
            for (var d = known; d > known - 7; d--) if (double.IsFinite(Celsius(d))) (cold, warm, days) = (cold + Cold(Celsius(d)), warm + Warm(Celsius(d)), days + 1);
            (cold, warm) = days > 0 ? (cold / days, warm / days) : (0, 0);
            var a = 2 * Math.PI * h / 24;
            var reference = 0.6 * usual + 0.4 * week;
            return ([(float)(usual - 1), (float)(week - usual), (float)(weeks - usual), (float)(recent - usual), (float)(yesterday - 1),
                (float)Math.Sin(a), (float)Math.Cos(a), (float)Math.Sin(2 * a), (float)Math.Cos(2 * a),
                kind == DayKind.Working ? 1 : 0, kind == DayKind.Saturday ? 1 : 0, kind == DayKind.Holiday ? 1 : 0, (day - known) / 7f, have ? 1 : 0,
                have ? (float)Cold(t) : 0, have ? (float)Warm(t) : 0, have && days > 0 ? (float)(Cold(t) - cold) : 0, have && days > 0 ? (float)(Warm(t) - warm) : 0,
                double.IsFinite(Celsius(day - 7)) && have ? (float)((t - Celsius(day - 7)) / 10) : 0, first.AddDays(day).DayOfWeek == DayOfWeek.Monday ? 1 : 0], level, reference);
        }
    }

    /// <summary>Adds what the network expects to every feeder of a simple forecast that has enough days. Uses nothing but its input.</summary>
    /// <param name="use">Otherwise the network only runs beside the simple forecast and nothing rests on it.</param>
    public static LoadForecast Learn(LoadForecast simple, IEnumerable<(string Feeder, LoadDay Day)> days, bool use, CancellationToken cancel = default)
    {
        var series = new List<Series>();
        foreach (var g in days.GroupBy(d => d.Feeder, d => d.Day))
        {
            var known = g.Where(d => d.Complete).OrderBy(d => d.Day).ToList();
            if (known.Count < MinDays || !simple.Feeders.ContainsKey(g.Key)) continue;
            var first = known[0].Day;
            var kw = Enumerable.Range(0, known[^1].Day.DayNumber - first.DayNumber + 1).Select(_ => new double?[24]).ToArray();
            foreach (var d in known) kw[d.Day.DayNumber - first.DayNumber] = d.Kw;
            series.Add(new(g.Key, first, kw, [.. Enumerable.Range(0, kw.Length + Ahead).Select(i => simple.Temperatures.TryGetValue(first.AddDays(i), out var t) ? t : double.NaN)]));
        }
        if (series.Count == 0) return simple;

        // Once without the last weeks, to see how good it is, and once with everything, to be used.
        var trial = Teach(series, Checked, cancel);
        var net = Teach(series, 0, cancel);
        if (trial is null || net is null) return simple;
        var result = simple.Feeders.ToDictionary(f => f.Key, f => f.Value);
        foreach (var (feeder, forecast) in series.AsParallel().Select(s =>
        {
            var old = simple.Feeders[s.Feeder];
            var expected = new Dictionary<DateOnly, NetworkDay>();
            double missed = 0, used = 0; var checkedDays = 0;
            // Of every hour checked: how many times farther than the edge of the range the measurement was.
            var far = new List<(int Day, double Times)>();
            var peaks = new List<double>();
            for (var d = s.Days - Checked; d < s.Days; d++)
            {
                if (Expect(trial, s, d, d - 1) is not { } day) continue;
                double highest = 0;
                for (var h = 0; h < 24; h++)
                {
                    if (s.Kw(d, h) is not { } kw) continue;
                    (missed, used) = (missed + Math.Abs(day.Kw[h] - kw), used + kw);
                    far.Add((d, Math.Abs(kw - day.Kw[h]) / Math.Max(1e-6, kw >= day.Kw[h] ? day.High[h] - day.Kw[h] : day.Kw[h] - day.Low[h])));
                    highest = Math.Max(highest, kw);
                }
                if (highest <= 0) continue;
                checkedDays++;
                peaks.Add(highest / Math.Max(1e-6, day.Kw.Max()) - 1);
                if (d >= s.Days - 7) expected[s.First.AddDays(d)] = day;
            }
            if (checkedDays < FeederForecast.MinChecked || used <= 0) return (s.Feeder, old);
            peaks.Sort();
            // A network is too sure of itself on days it has not seen, so its range is widened until it holds what it says. How well that
            // works is measured on the last week with the widening found on the days before it.
            var before = Widening(far.Where(x => x.Day < s.Days - 7).Select(x => x.Times));
            var last = far.Where(x => x.Day >= s.Days - 7).ToList();
            var inside = last.Count == 0 ? 0 : last.Count(x => x.Times <= before) / (double)last.Count;
            var wider = Widening(far.Select(x => x.Times));
            foreach (var (day, value) in expected.ToList()) expected[day] = Widen(value, wider);
            var check = new NetworkCheck(checkedDays, missed / used, Math.Clamp(peaks[Math.Min(peaks.Count - 1, (int)Math.Ceiling(0.9 * peaks.Count) - 1)], 0.05, 0.5), inside);
            for (var d = s.Days; d < s.Days + Ahead; d++) if (Expect(net, s, d, s.Days - 1) is { } day) expected[s.First.AddDays(d)] = Widen(day, wider);
            return (s.Feeder, old.WithNetwork(expected, check, use && old.Check is { } c && check.Error < c.Error * (1 - Better)));
        }).ToList()) result[feeder] = forecast;
        return new(result, simple.Temperatures);
    }

    /// <summary>So many times wider the range has to be for eight of ten measurements to fall inside.</summary>
    private static double Widening(IEnumerable<double> times)
    {
        var sorted = times.Order().ToList();
        return sorted.Count == 0 ? 1 : Math.Clamp(sorted[(int)Math.Min(sorted.Count - 1, Math.Ceiling(0.8 * sorted.Count))], 0.5, 5);
    }

    private static NetworkDay Widen(NetworkDay day, double times) => new([.. day.Low.Select((v, h) => Math.Max(0, day.Kw[h] - times * (day.Kw[h] - v)))], day.Kw, [.. day.High.Select((v, h) => day.Kw[h] + times * (v - day.Kw[h]))]);

    private static NetworkDay? Expect(NeuralNet net, Series s, int day, int known)
    {
        var (low, mid, high) = (new double[24], new double[24], new double[24]);
        var pass = net.NewPass();
        for (var h = 0; h < 24; h++)
        {
            if (s.See(day, h, known) is not var (x, level, reference)) return null;
            var y = net.Run(x, pass).ToArray();
            Array.Sort(y);
            (low[h], mid[h], high[h]) = (Math.Max(0, (reference + y[0]) * level), Math.Max(0, (reference + y[1]) * level), Math.Max(0, (reference + y[2]) * level));
        }
        return new(low, mid, high);
    }

    private static NeuralNet? Teach(List<Series> series, int without, CancellationToken cancel)
    {
        var random = new Random(9);
        var (inputs, targets) = (new List<float[]>(), new List<float>());
        var possible = series.Sum(s => Math.Max(0, s.Days - without - 14) * 24L);
        var keep = Math.Min(1, MostExamples / (double)Math.Max(1, possible));
        foreach (var s in series)
            for (var d = 14; d < s.Days - without; d++)
                for (var h = 0; h < 24; h++)
                {
                    if (random.NextDouble() > keep || s.Kw(d, h) is not { } kw) continue;
                    // Mostly for tomorrow, but it has to manage a week as well.
                    var ahead = random.NextDouble() < 0.6 ? 1 : random.Next(2, Ahead + 1);
                    if (d - ahead < 10 || s.See(d, h, d - ahead) is not var (x, level, reference)) continue;
                    inputs.Add(x);
                    targets.Add((float)(kw / level - reference));
                }
        if (inputs.Count < 500) return null;
        var net = NeuralNet.Create(Shape, 4);
        // Few examples are gone through more often.
        var epochs = Math.Clamp(Epochs * 20_000 / inputs.Count, Epochs, 25);
        Trainer.Run(net, inputs, (values, i, g) =>
        {
            double loss = 0;
            for (var q = 0; q < 3; q++)
            {
                var miss = targets[i] - values.Span[q];
                // A little rounded at the bottom, so that it settles.
                var soft = Math.Clamp(Math.Abs(miss) / 0.02, 0, 1);
                g[q] = (float)((miss > 0 ? -Quantiles[q] : 1 - Quantiles[q]) * soft);
                loss += miss > 0 ? Quantiles[q] * miss : (Quantiles[q] - 1) * miss;
            }
            return loss;
        }, epochs, 3e-3, 6, cancel: cancel);
        return net;
    }
}
