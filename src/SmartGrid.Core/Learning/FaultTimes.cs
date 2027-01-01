namespace SmartGrid.Core.Learning;

/// <summary>A part of the week or a month with more faults than the others.</summary>
/// <param name="Hour">Start of the six hours, null for a month.</param>
/// <param name="Month">Null for a part of the week.</param>
/// <param name="Count">On so many days there was a fault in it.</param>
/// <param name="Expected">So many would be if faults did not choose the time.</param>
public sealed record FaultTime(bool Weekend, int? Hour, int? Month, int Count, double Expected);

/// <summary>When faults come. Only what chance can hardly explain is told, because some part of the week always has the most.</summary>
public static class FaultTimes
{
    public const int PartHours = 6, LeastFaults = 20, LeastDays = 180, DaysForMonths = 730;
    private const double Chance = 0.05;

    public static IReadOnlyList<FaultTime> Find(IReadOnlyList<DateTime> faults, DateTime since, DateTime now)
    {
        static bool Weekend(DateTime t) => t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var (from, to) = (since.Date.AddDays(1), now.Date);
        var days = (int)(to - from).TotalDays;
        // A storm makes many faults in one evening, and says nothing about other evenings.
        var times = faults.Where(t => t >= from && t < to).Select(t => t.Date.AddHours(t.Hour / PartHours * PartHours)).Distinct().ToList();
        if (days < LeastDays || times.Count < LeastFaults) return [];
        var calendar = Enumerable.Range(0, days).Select(d => from.AddDays(d)).ToList();
        var parts = calendar.Count * (24 / PartHours);
        List<FaultTime> all = [];
        foreach (var weekend in new[] { false, true })
            for (var hour = 0; hour < 24; hour += PartHours)
                all.Add(new(weekend, hour, null, times.Count(t => Weekend(t) == weekend && t.Hour == hour), (double)times.Count * calendar.Count(d => Weekend(d) == weekend) / parts));
        // One year cannot tell a month that is always bad from one that was bad once.
        if (days >= DaysForMonths)
            for (var month = 1; month <= 12; month++) all.Add(new(false, null, month, times.Count(t => t.Month == month), (double)times.Count * calendar.Count(d => d.Month == month) / calendar.Count));
        return [.. all.Where(t => Poisson.AtLeast(t.Count, t.Expected) * all.Count < Chance).OrderByDescending(t => t.Count / t.Expected)];
    }
}
