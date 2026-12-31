namespace SmartGrid.Core.Learning;

/// <summary>How long a spare part will last, from how it was spent.</summary>
/// <param name="PerMonth">Spent in thirty days, on average.</param>
/// <param name="Jobs">On so many jobs it was spent in that time.</param>
/// <param name="DaysLeft">Until what is on hand is spent at this rate.</param>
/// <param name="Level">At this quantity it has to be ordered, or it may run out before the delivery.</param>
/// <param name="Order">Proposed quantity: until the delivery and three months more.</param>
public sealed record StockForecast(double PerMonth, int Jobs, int Days, double DaysLeft, double Level, double Order, bool OrderNow)
{
    public const int LeastJobs = 5, LeastDays = 60, Window = 365, Cover = 90;
    /// <summary>In nineteen deliveries of twenty the part does not run out before it arrives.</summary>
    private const double Margin = 1.65;

    /// <param name="used">What each job took, when; a job that brought everything back is not among them.</param>
    /// <param name="since">From when it is known what was spent.</param>
    /// <param name="lead">Days from the order to the delivery.</param>
    /// <param name="whole">The part is counted in pieces.</param>
    /// <returns>Null when it was spent too seldom to say anything.</returns>
    public static StockForecast? Of(IEnumerable<(DateTime At, double Quantity)> used, double onHand, DateTime since, DateTime now, int lead, bool whole)
    {
        var from = since > now.AddDays(-Window) ? since : now.AddDays(-Window);
        var jobs = used.Where(u => u.At >= from && u.Quantity > 0).Select(u => u.Quantity).ToList();
        var days = (now - from).TotalDays;
        if (jobs.Count < LeastJobs || days < LeastDays) return null;
        var rate = jobs.Sum() / days;
        // Jobs come independently of each other, so the spread comes from their number and from how much each of them takes.
        var level = rate * lead + Margin * Math.Sqrt(jobs.Sum(q => q * q) / days * lead);
        double Up(double x) => whole ? Math.Ceiling(x - 1e-9) : Math.Ceiling(x / 5 - 1e-9) * 5;
        level = Up(level);
        var have = Math.Max(0, onHand);
        return new(rate * 30, jobs.Count, (int)days, have / rate, level, Up(Math.Max(0, level + rate * Cover - have)), have < level);
    }
}
