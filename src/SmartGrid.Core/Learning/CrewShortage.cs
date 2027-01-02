namespace SmartGrid.Core.Learning;

/// <summary>A crew was away on an order.</summary>
public sealed record CrewAway(int Order, int Crew, DateTime From, DateTime To);

/// <param name="Reached">When a crew began, null when it is not written down.</param>
public sealed record UrgentJob(int Order, DateTime At, DateTime? Reached);

/// <param name="Hour">Start of the six hours.</param>
/// <param name="Caught">So many urgent orders found every crew away.</param>
public sealed record ShortTime(bool Weekend, int Hour, int Urgent, int Caught);

/// <param name="Wait">The middle wait for a crew when all were away.</param>
/// <param name="Otherwise">The same when at least one was free.</param>
public sealed record CrewShortage(int Urgent, int Caught, TimeSpan? Wait, TimeSpan? Otherwise, IReadOnlyList<ShortTime> Times)
{
    public const int LeastUrgent = 10, PartHours = 6;
    private const int LeastCaught = 3, LeastWaits = 3;
    private const double Often = 0.25;
    private static readonly TimeSpan Around = TimeSpan.FromDays(30);

    /// <returns>Null when there were too few urgent orders.</returns>
    public static CrewShortage? Of(IReadOnlyList<UrgentJob> urgent, IReadOnlyList<CrewAway> jobs)
    {
        static bool IsWeekend(DateTime t) => t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var ordered = jobs.OrderBy(j => j.From).ToList();
        List<(UrgentJob Job, bool Caught)> seen = [];
        foreach (var u in urgent)
        {
            // How many crews there were then is known only from who worked around that time.
            var near = ordered.Where(j => j.From <= u.At + Around && j.To >= u.At - Around).ToList();
            var crews = near.Select(j => j.Crew).Distinct().Count();
            if (crews == 0) continue;
            seen.Add((u, near.Where(j => j.Order != u.Order && j.From <= u.At && j.To > u.At).Select(j => j.Crew).Distinct().Count() >= crews));
        }
        if (seen.Count < LeastUrgent) return null;
        TimeSpan? Middle(bool caught)
        {
            var waits = seen.Where(s => s.Caught == caught && s.Job.Reached > s.Job.At).Select(s => s.Job.Reached!.Value - s.Job.At).Order().ToList();
            return waits.Count < LeastWaits ? null : waits[waits.Count / 2];
        }
        var times = seen.GroupBy(s => (Weekend: IsWeekend(s.Job.At), Hour: s.Job.At.Hour / PartHours * PartHours)).Select(g => new ShortTime(g.Key.Weekend, g.Key.Hour, g.Count(), g.Count(s => s.Caught)))
            .Where(t => t.Caught >= LeastCaught && t.Caught >= Often * t.Urgent).OrderByDescending(t => t.Caught).ThenBy(t => t.Weekend).ThenBy(t => t.Hour).ToList();
        return new(seen.Count, seen.Count(s => s.Caught), Middle(true), Middle(false), times);
    }
}
