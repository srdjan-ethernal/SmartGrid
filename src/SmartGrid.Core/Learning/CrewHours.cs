namespace SmartGrid.Core.Learning;

/// <summary>How long a crew has been at work in the last 24 hours, on the way included.</summary>
public static class CrewHours
{
    /// <summary>Our assumption: twelve hours of work in a day and a night. Every utility has its own rule. From <see cref="Near"/> on one more job goes over it.</summary>
    public const double Most = 12, Near = 10;
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <param name="work">The end is null while the work lasts.</param>
    public static double Of(IEnumerable<(DateTime From, DateTime? To)> work, DateTime now)
    {
        var (since, hours, until) = (now - Window, 0.0, DateTime.MinValue);
        // What took longer than a day is an order closed late or not at all, and the crew has slept in between.
        foreach (var (from, to) in work.Where(w => (w.To ?? now) - w.From <= Window).Select(w => (From: w.From > since ? w.From : since, To: w.To is { } end && end < now ? end : now)).Where(w => w.To > w.From).OrderBy(w => w.From))
        {
            // Two orders at once are one crew.
            var start = from > until ? from : until;
            if (to <= start) continue;
            hours += (to - start).TotalHours;
            until = to;
        }
        return hours;
    }
}
