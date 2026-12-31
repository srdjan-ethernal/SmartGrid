namespace SmartGrid.Core.Learning;

/// <summary>What the daily use of a meter looks like. The order is that of the last layer of the network: only add at the end.</summary>
public enum MeterKind { Usual, Partial, Stopped, Empty, Slowing, Solar, Growth }

public sealed record MeterAnswer(MeterKind Kind, double Confidence, IReadOnlyList<double> Shares);

/// <summary>
/// Tells from ninety days of one meter why its use has changed. A meter that is bypassed keeps the restlessness of a home in which people
/// live, only smaller; an empty home becomes quiet; a broken meter stands still or slows down little by little; a solar roof takes away
/// more on clear days. A plain comparison of two averages sees the same drop in all of them.
/// </summary>
public static class MeterModel
{
    public const int Days = 90, Channels = 3;
    public const string Name = "meter";
    public static readonly IReadOnlyList<LayerShape> Shape =
        [new("conv", Channels, 16, 7, 1), new("conv", 16, 24, 7, 2), new("conv", 24, 32, 5, 2), new("pool", 32, 64), new("dense", 64, 24), new("dense", 24, 7)];

    /// <param name="own">Energy by day, the oldest first, not a number where there was no reading.</param>
    /// <param name="station">The average of the other meters at the station for the same days: takes the season and the weather out.</param>
    public static float[]? Input(IReadOnlyList<double> own, IReadOnlyList<double> station)
    {
        if (own.Count != Days || station.Count != Days) return null;
        var known = own.Where(double.IsFinite).ToList();
        if (known.Count < Days * 0.6) return null;
        double Level(IReadOnlyList<double> x) { var first = x.Take(30).Where(double.IsFinite).ToList(); var part = first.Count >= 10 ? first : [.. x.Where(double.IsFinite)]; return part.Count == 0 ? 0 : part.Average(); }
        var (level, around) = (Level(own), Level(station));
        if (level < 0.3) level = Math.Max(0.3, known.Average());
        var input = new float[Days * Channels];
        var last = 1.0;
        for (var d = 0; d < Days; d++)
        {
            var season = around > 0 && double.IsFinite(station[d]) && station[d] > 0 ? station[d] / around : 1;
            if (double.IsFinite(own[d])) last = own[d] / level / Math.Clamp(season, 0.2, 5);
            input[d * Channels] = (float)Math.Min(last, 4) - 1;
            // The small values matter as much as the large ones: a meter at two percent is not one at twenty.
            input[d * Channels + 1] = (float)Math.Max(Math.Log10(Math.Max(last, 1e-3)), -3);
            input[d * Channels + 2] = (float)Math.Clamp(season - 1, -1, 3);
        }
        return input;
    }

    public static MeterAnswer Ask(NeuralNet net, float[] input)
    {
        var shares = NeuralNet.Shares(net.Run(input));
        var best = Array.IndexOf(shares, shares.Max());
        return new((MeterKind)best, shares[best], shares);
    }

    public static string Text(this MeterKind kind) => kind switch
    {
        MeterKind.Partial => L("deo potrošnje zaobilazi brojilo"),
        MeterKind.Stopped => L("brojilo stoji"),
        MeterKind.Empty => L("stan je prazan"),
        MeterKind.Slowing => L("brojilo polako usporava"),
        MeterKind.Solar => L("ugrađeni solarni paneli"),
        MeterKind.Growth => L("novi veliki potrošač"),
        _ => L("uobičajena potrošnja"),
    };

    /// <summary>A visit makes sense.</summary>
    public static bool WorthVisit(this MeterKind kind) => kind is MeterKind.Partial or MeterKind.Stopped or MeterKind.Slowing;
}

/// <summary>Made up homes and what happens to their meters. Only a beginning, until the results of real visits are there.</summary>
public static class MeterSimulator
{
    public static (double[] Own, double[] Station) Make(MeterKind kind, Random r, bool hard = false)
    {
        double U(double a, double b) => a + r.NextDouble() * (b - a);
        var n = MeterModel.Days;
        var (own, station) = (new double[n], new double[n]);
        var usual = Math.Exp(U(Math.Log(3), Math.Log(40)));
        var spread = U(0.08, hard ? 0.45 : 0.3);
        var weekend = U(0.8, 1.4);
        var (season, others) = (U(-0.35, 0.35), U(5, 15));
        var from = r.Next(hard ? 8 : 20, hard ? 84 : 76);
        var holds = U(0.12, hard ? 0.75 : 0.6);
        var rest = U(0.01, 0.12);
        var pace = U(0.006, 0.03);
        var panels = U(0.35, 1.1);
        var more = U(1.35, 2.8);
        var first = r.Next(7);
        // Some of the usual homes are away for a week or two: nothing to look for there.
        var (awayFrom, awayDays) = kind == MeterKind.Usual && r.NextDouble() < 0.25 ? (r.Next(5, 70), r.Next(4, 17)) : (-1, 0);
        var walk = 1.0;
        for (var d = 0; d < n; d++)
        {
            var part = 1 + season * d / n;
            station[d] = others * part * U(0.93, 1.07);
            walk = Math.Clamp(walk + 0.03 * NeuralNet.Normal(r), 0.75, 1.3);
            var use = usual * part * walk * Math.Max(0.15, 1 + spread * NeuralNet.Normal(r)) * ((d + first) % 7 >= 5 ? weekend : 1);
            var quiet = usual * rest * U(0.93, 1.07);
            if (d >= awayFrom && d < awayFrom + awayDays) use = quiet;
            if (d >= from)
                use = kind switch
                {
                    MeterKind.Partial => use * holds,
                    MeterKind.Stopped => r.NextDouble() < 0.9 ? 0 : 0.01,
                    MeterKind.Empty => quiet + (r.NextDouble() < 0.04 ? use * 0.3 : 0),
                    MeterKind.Slowing => use * Math.Max(0.1, 1 - pace * (d - from)),
                    MeterKind.Solar => Math.Max(usual * 0.08, use - usual * panels * (r.NextDouble() < 0.55 ? U(0.7, 1) : U(0.05, 0.4))),
                    MeterKind.Growth => use * more,
                    _ => use,
                };
            own[d] = r.NextDouble() < 0.02 ? double.NaN : Math.Round(use, 2);
        }
        return (own, station);
    }

    public static List<Example> Examples(int count, int seed, bool hard = false)
    {
        var kinds = Enum.GetValues<MeterKind>().Length;
        return [.. Enumerable.Range(0, count).AsParallel().AsOrdered().Select(k =>
        {
            var kind = (MeterKind)(k % kinds);
            var (own, station) = Make(kind, new Random(seed * 1_000_003 + k), hard);
            return MeterModel.Input(own, station) is { } input ? new Example(input, (int)kind) : null;
        }).OfType<Example>()];
    }
}
