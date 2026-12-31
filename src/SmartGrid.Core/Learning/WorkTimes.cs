namespace SmartGrid.Core.Learning;

/// <summary>A possible time of a planned work with everything that speaks for and against it.</summary>
/// <param name="EnergyKwh">Not supplied because of the work.</param>
/// <param name="Schools">Schools and similar places that would be without supply while people are there.</param>
/// <param name="Storm">What the forecast says against work on a line, empty when nothing or not known yet.</param>
/// <param name="Orders">Planned for the same day.</param>
/// <param name="Crews">On the list.</param>
public sealed record TimeOption(DateTime From, DateTime To, int Dark, double EnergyKwh, double Loading, IReadOnlyList<string> Schools, string Storm, int Orders, int Crews)
{
    public bool Weekend => From.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    /// <summary>Outside the regular working time of the crews.</summary>
    public bool Overtime => Weekend || From.TimeOfDay < TimeSpan.FromHours(7) || To.Date > From.Date || To.TimeOfDay > TimeSpan.FromHours(16);
    public bool Busy => Crews > 0 && Orders >= Crews;

    /// <summary>
    /// The lower the better: the energy that is not supplied, increased by our assumption of what else a bad time costs. Two customers
    /// without supply count more than a loaded cable.
    /// </summary>
    public double Cost => (EnergyKwh + 0.1 * Dark + 1) * (Overtime ? 1.3 : 1) * (Storm != "" ? 3 : 1) * (Busy ? 1.5 : 1) * (1 + 0.5 * Schools.Count) * (Loading > 90 ? 1.2 : 1);
}

public static class WorkTimes
{
    public const int Shown = 5;

    /// <summary>The best ones, at most two of a day, so that there is something to choose from.</summary>
    public static IReadOnlyList<TimeOption> Best(IEnumerable<TimeOption> all) =>
        [.. all.OrderBy(o => o.Cost).ThenBy(o => o.From).GroupBy(o => o.From.Date).SelectMany(g => g.Take(2)).OrderBy(o => o.Cost).ThenBy(o => o.From).Take(Shown)];
}
