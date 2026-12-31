namespace SmartGrid.Core.Learning;

/// <summary>One outage, as far as it matters for the figure.</summary>
/// <param name="Interrupted">Customers interrupted for longer than a short break.</param>
public sealed record OutageWeight(int Id, string Feeder, double CustomerMinutes, double Interrupted);

/// <param name="Name">Feeder.</param>
/// <param name="Minutes">Of SAIDI, positive when it has become worse.</param>
public sealed record ChangePart(string Name, double Minutes);

/// <summary>Why SAIDI differs between two periods of the same length.</summary>
/// <param name="ByCount">Minutes of the change because there were more or fewer outages.</param>
/// <param name="BySize">Because an outage took more or fewer customers.</param>
/// <param name="ByLength">Because the customers waited longer or shorter.</param>
/// <param name="CountByChance">The difference in number is no greater than chance makes it.</param>
/// <param name="Largest">The outage that weighs most in the later period.</param>
/// <param name="WithoutLargest">SAIDI of the later period if that outage had not happened.</param>
/// <param name="Worse">Feeders that have added most, the greatest first.</param>
/// <param name="Better">Feeders that have taken away most.</param>
public sealed record SaidiChange(double Before, double Now, double ByCount, double BySize, double ByLength, int CountBefore, int CountNow, bool CountByChance,
    OutageWeight Largest, double WithoutLargest, IReadOnlyList<ChangePart> Worse, IReadOnlyList<ChangePart> Better)
{
    private const int Shown = 3;
    /// <summary>Below this the change is not worth explaining.</summary>
    private const double LeastMinutes = 0.05, LeastShare = 0.05;

    /// <summary>The later figure is higher only because of one outage.</summary>
    public bool OneOutage => Now > Before && WithoutLargest <= Before;

    /// <summary>
    /// SAIDI is the number of outages, times the customers in one, times the minutes of one customer. The change is divided among the three
    /// with the logarithmic mean, so that the parts always add up to the whole. Null when there is nothing to compare or explain.
    /// </summary>
    public static SaidiChange? Of(IReadOnlyList<OutageWeight> before, IReadOnlyList<OutageWeight> now, int customers)
    {
        // Short breaks are in no part of this figure.
        var (a, b) = (before.Where(o => o.Interrupted > 0 && o.CustomerMinutes > 0).ToList(), now.Where(o => o.Interrupted > 0 && o.CustomerMinutes > 0).ToList());
        if (customers <= 0 || a.Count == 0 || b.Count == 0) return null;
        var (m0, m1, i0, i1) = (a.Sum(o => o.CustomerMinutes), b.Sum(o => o.CustomerMinutes), a.Sum(o => o.Interrupted), b.Sum(o => o.Interrupted));
        var (s0, s1) = (m0 / customers, m1 / customers);
        if (Math.Abs(s1 - s0) < Math.Max(LeastMinutes, LeastShare * s0)) return null;
        var mean = (s1 - s0) / Math.Log(s1 / s0);
        double Part(double x0, double x1) => mean * Math.Log(x1 / x0);
        var largest = b.MaxBy(o => o.CustomerMinutes)!;
        var (old, late) = (a.GroupBy(o => o.Feeder).ToDictionary(g => g.Key, g => g.Sum(o => o.CustomerMinutes)), b.GroupBy(o => o.Feeder).ToDictionary(g => g.Key, g => g.Sum(o => o.CustomerMinutes)));
        var feeders = old.Keys.Union(late.Keys).Where(f => f != "").Select(f => new ChangePart(f, (late.GetValueOrDefault(f) - old.GetValueOrDefault(f)) / customers)).Where(f => Math.Abs(f.Minutes) >= LeastMinutes).ToList();
        return new(s0, s1, Part(a.Count, b.Count), Part(i0 / a.Count, i1 / b.Count), Part(m0 / i0, m1 / i1), a.Count, b.Count, Math.Abs(b.Count - a.Count) < 2 * Math.Sqrt(a.Count + b.Count),
            largest, s1 - largest.CustomerMinutes / customers, [.. feeders.Where(f => f.Minutes > 0).OrderByDescending(f => f.Minutes).Take(Shown)], [.. feeders.Where(f => f.Minutes < 0).OrderBy(f => f.Minutes).Take(Shown)]);
    }
}
