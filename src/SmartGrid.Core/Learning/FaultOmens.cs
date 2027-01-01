namespace SmartGrid.Core.Learning;

/// <summary>An unplanned interruption at the head of a feeder.</summary>
/// <param name="Short">Over by itself in a few minutes.</param>
public sealed record FeederTrip(string Feeder, DateTime At, bool Short);

/// <summary>A feeder on which short interruptions come more often than chance makes them.</summary>
/// <param name="Days">On so many different days of the last month.</param>
/// <param name="Usual">So many are usual in a month.</param>
/// <param name="Before">How often it was like this before, on any feeder, since records exist.</param>
/// <param name="Followed">After so many of those a long interruption came on the same feeder within a month.</param>
public sealed record FaultOmen(string Feeder, IReadOnlyList<DateTime> Days, double Usual, int Before, int Followed);

/// <summary>
/// Overhead lines and joints often fail for a few seconds several times before they fail for good. Counts the days with short interruptions,
/// and says how often such a month has really ended with a long one, so that nobody has to believe the warning blindly.
/// </summary>
public static class FaultOmens
{
    public const int Window = 30, Least = 3, UsualDays = 365;
    /// <summary>The probability that any feeder looks like this only by chance.</summary>
    private const double Chance = 0.05;

    /// <param name="since">From when interruptions are written down.</param>
    /// <param name="feeders">All of them, also those without interruptions.</param>
    public static IReadOnlyList<FaultOmen> Find(IReadOnlyList<FeederTrip> trips, int feeders, DateTime since, DateTime now)
    {
        var from = since > now.AddDays(-UsualDays) ? since : now.AddDays(-UsualDays);
        var months = (now.AddDays(-Window) - from).TotalDays / Window;
        // Without a few months of records nobody knows what is usual.
        if (feeders <= 0 || months < 3) return [];
        // One storm opens the same line many times in a day.
        var shorts = trips.Where(t => t.Short && t.At <= now).GroupBy(t => t.Feeder).ToDictionary(g => g.Key, g => g.GroupBy(t => t.At.Date).Select(d => d.Min(t => t.At)).Order().ToList());
        var longs = trips.Where(t => !t.Short).ToLookup(t => t.Feeder, t => t.At);
        var network = shorts.Values.Sum(d => d.Count(x => x >= from && x < now.AddDays(-Window))) / (double)feeders;
        // Three calm months on one feeder say little, so the whole network is counted as one more year of it.
        double Usual(List<DateTime> days) => Math.Max((days.Count(x => x >= from && x < now.AddDays(-Window)) + network) / (2 * months), 0.05);
        List<(string Feeder, List<DateTime> Days, double Usual)> now_ = [];
        foreach (var (feeder, all) in shorts)
        {
            var days = all.Where(x => x >= now.AddDays(-Window)).ToList();
            var usual = Usual(all);
            // A long interruption after them has already shown where the trouble was.
            if (days.Count >= Least && !longs[feeder].Any(x => x >= days[0]) && Poisson.AtLeast(days.Count, usual) * feeders < Chance) now_.Add((feeder, days, usual));
        }
        if (now_.Count == 0) return [];
        var (before, followed) = Record(shorts, longs, now);
        return [.. now_.OrderByDescending(x => x.Days.Count / x.Usual).Select(x => new FaultOmen(x.Feeder, x.Days, x.Usual, before, followed))];
    }

    /// <summary>What has become of the earlier ones whose month is over. One series counts once.</summary>
    private static (int Before, int Followed) Record(Dictionary<string, List<DateTime>> shorts, ILookup<string, DateTime> longs, DateTime now)
    {
        var (before, followed) = (0, 0);
        foreach (var (feeder, days) in shorts)
            for (var i = Least - 1; i < days.Count; i++)
            {
                if ((days[i] - days[i - Least + 1]).TotalDays > Window || longs[feeder].Any(x => x >= days[i - Least + 1] && x <= days[i])) continue;
                var end = days[i].AddDays(Window);
                if (end > now) break;
                before++;
                if (longs[feeder].Any(x => x > days[i] && x <= end)) followed++;
                while (i + 1 < days.Count && days[i + 1] <= end) i++;
                i += Least - 1;
            }
        return (before, followed);
    }
}

/// <summary>Events that come independently of each other.</summary>
public static class Poisson
{
    /// <summary>The probability of so many or more when <paramref name="mean"/> are expected.</summary>
    public static double AtLeast(int count, double mean) => count <= 0 ? 1 : Math.Clamp(1 - AtMost(count - 1, mean), 0, 1);

    public static double AtMost(int count, double mean)
    {
        if (count < 0) return 0;
        if (mean <= 0) return 1;
        // From logarithms, so that a large mean does not turn into zero.
        var (sum, log) = (0.0, -mean);
        for (var k = 0; k <= count; k++)
        {
            if (k > 0) log += Math.Log(mean / k);
            sum += Math.Exp(log);
        }
        return Math.Min(1, sum);
    }
}
