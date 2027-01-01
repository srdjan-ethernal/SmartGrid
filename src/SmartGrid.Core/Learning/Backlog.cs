namespace SmartGrid.Core.Learning;

/// <summary>An order that waits for its turn.</summary>
/// <param name="Hours">How long the work will take one crew.</param>
/// <param name="Due">Until when it should be done, null when nobody has said.</param>
public sealed record WaitingWork(int Id, int Priority, double Hours, DateTime? Due, DateTime Opened);

/// <summary>How long an order was waiting, whatever became of it.</summary>
/// <param name="NotBefore">The day it was planned for.</param>
public sealed record OrderLife(DateTime Opened, DateTime? NotBefore, DateTime? Closed);

/// <summary>What will not be ready in time at the speed at which work is done now.</summary>
/// <param name="PerWeek">Hours of work the crews finish in a good week.</param>
/// <param name="Weeks">Until everything that waits is done.</param>
/// <param name="Late">With the day when each of them will probably be done.</param>
/// <param name="Growth">So many more orders are opened in a week than finished; negative when fewer. Zero when it may be chance.</param>
public sealed record Backlog(double Hours, double PerWeek, double Weeks, IReadOnlyList<(WaitingWork Work, DateTime Ready)> Late, double Growth)
{
    public const int WeeksBack = 12, LeastDone = 10, LeastWeeks = 4;

    /// <param name="done">Hours of each finished order, with the time when it was finished.</param>
    /// <param name="lives">All orders that were open at some time in the last weeks.</param>
    /// <returns>Null when too little was finished to know the speed.</returns>
    public static Backlog? Of(IReadOnlyList<WaitingWork> waiting, IReadOnlyList<(DateTime At, double Hours)> done, IReadOnlyList<OrderLife> lives, int crews, DateTime now)
    {
        var from = now.AddDays(-7 * WeeksBack);
        int Week(DateTime t) => (int)((now - t).TotalDays / 7);
        var recent = done.Where(d => d.At >= from && d.At < now && d.Hours > 0).ToList();
        if (recent.Count < LeastDone) return null;
        var weeks = new double[WeeksBack];
        foreach (var (at, hours) in recent) weeks[Math.Min(Week(at), WeeksBack - 1)] += hours;
        // A week in which everything was done does not say how much more could have been. Only those count after which work was left for every crew.
        bool Full(int week)
        {
            var end = now.AddDays(-7 * week);
            return lives.Count(l => l.Opened <= end.AddDays(-7) && !(l.NotBefore > end) && !(l.Closed <= end)) >= Math.Max(crews, 1);
        }
        var full = weeks.Where((_, week) => Full(week)).Order().ToList();
        if (full.Count < LeastWeeks) return null;
        // Of those a good one: one in four is better.
        var speed = full[(int)(0.75 * (full.Count - 1))];
        if (speed <= 0) return null;
        // What nobody gave a day goes by its age. A more urgent one is done first even when its day is later.
        var queue = waiting.OrderByDescending(w => w.Priority).ThenBy(w => w.Due ?? DateTime.MaxValue).ThenBy(w => w.Opened).ToList();
        List<(WaitingWork, DateTime)> late = [];
        var sum = 0.0;
        foreach (var w in queue)
        {
            sum += w.Hours;
            var ready = now.AddDays(7 * sum / speed);
            if (w.Due is { } due && ready.Date > due.Date) late.Add((w, ready));
        }
        var (inside, outside) = (lives.Count(l => l.Opened >= from && l.Opened < now), lives.Count(l => l.Closed >= from && l.Closed < now));
        var growth = Math.Abs(inside - outside) < 2 * Math.Sqrt(inside + outside) ? 0 : (inside - outside) / (double)WeeksBack;
        return new(sum, speed, sum / speed, late, growth);
    }
}
