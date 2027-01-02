namespace SmartGrid.Core.Learning;

/// <summary>What came after the same alarm before.</summary>
/// <param name="Cases">So many times it came while the feeder had supply.</param>
/// <param name="Followed">So many of them were followed by a long outage of the feeder.</param>
/// <param name="Expected">So many would have been if the alarm meant nothing.</param>
/// <param name="Usual">The middle time from the alarm to the outage, null when none followed.</param>
public sealed record AlarmSequel(int Cases, int Followed, double Expected, TimeSpan? Usual)
{
    /// <summary>More often than chance can explain.</summary>
    public bool Warns => Followed >= AlarmSequels.LeastFollowed && Poisson.AtLeast(Followed, Expected) < AlarmSequels.Chance;
    /// <summary>It has never been followed by anything, and it had enough chances.</summary>
    public bool Passes => Followed == 0 && Cases >= AlarmSequels.LeastQuiet;
}

/// <summary>Counts whether an outage usually follows an alarm. It says what has been, and not why.</summary>
public static class AlarmSequels
{
    public const int LeastCases = 5, LeastFollowed = 3, LeastQuiet = 10;
    public const double Chance = 0.01;
    public static readonly TimeSpan Within = TimeSpan.FromHours(6);
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(1);

    /// <param name="alarms">When the same alarm came.</param>
    /// <param name="outages">Long outages of the same feeder; the end is null while one lasts.</param>
    /// <returns>Null when it has come too seldom to say anything.</returns>
    public static AlarmSequel? Of(IEnumerable<DateTime> alarms, IReadOnlyList<(DateTime From, DateTime? To)> outages, DateTime since, DateTime now)
    {
        List<TimeSpan> after = [];
        var (cases, last) = (0, DateTime.MinValue);
        foreach (var at in alarms.Where(a => a >= since && a <= now - Within).Order())
        {
            // An alarm that flickers for an hour is one warning.
            if (at - last < Within) continue;
            // One that came with an outage, or during it, warns of nothing.
            if (outages.Any(o => o.From <= at + Together && (o.To ?? now) >= at || o.From <= at + Together && o.From > at - Within)) continue;
            (cases, last) = (cases + 1, at);
            var next = outages.Where(o => o.From > at + Together && o.From <= at + Within).Select(o => o.From - at).ToList();
            if (next.Count > 0) after.Add(next.Min());
        }
        if (cases < LeastCases) return null;
        after.Sort();
        var days = Math.Max(1, (now - since).TotalDays);
        return new(cases, after.Count, cases * outages.Count(o => o.From >= since) * Within.TotalDays / days, after.Count == 0 ? null : after[after.Count / 2]);
    }
}
