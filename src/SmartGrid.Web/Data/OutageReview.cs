using SmartGrid.Core;

namespace SmartGrid.Web.Data;

public enum ReviewPhase { Reaction, Assignment, Departure, Travel, Permission, Repair, Restoration, NoOrder }

/// <summary>One stretch of an outage, from one moment to the next.</summary>
public sealed record PhaseTime(ReviewPhase Phase, DateTime From, DateTime To)
{
    public TimeSpan Length => To - From;
}

/// <summary>
/// Where the time of one unplanned outage went, from the trip to the last customer back: until the order was opened,
/// assigned, the crew left, arrived, got the permission, repaired, and until the supply was back. Moments that were not
/// written down are left out, and their time goes to the next step.
/// </summary>
/// <param name="Order">The first order opened for the outage, null without one.</param>
/// <param name="FirstBack">When the first station got supply again, by remote switching or by hand.</param>
/// <param name="Running">The outage still goes on, and the last step runs until now.</param>
public sealed record OutageReview(OutageRow Outage, OrderRow? Order, IReadOnlyList<PhaseTime> Phases, DateTime? FirstBack, int CustomersFirstBack, bool Running)
{
    public TimeSpan Total => Phases.Count == 0 ? TimeSpan.Zero : Phases[^1].To - Phases[0].From;
    public PhaseTime? Longest => Phases.MaxBy(p => p.Length);
    public TimeSpan? Of(ReviewPhase phase) => Phases.FirstOrDefault(p => p.Phase == phase)?.Length;
    public string Crew => Order?.Crew?.Name ?? "";

    public static string Text(ReviewPhase phase) => phase switch
    {
        ReviewPhase.Reaction => L("Do otvaranja naloga"),
        ReviewPhase.Assignment => L("Do dodele ekipi"),
        ReviewPhase.Departure => L("Do polaska ekipe"),
        ReviewPhase.Travel => L("Put do mesta"),
        ReviewPhase.Permission => L("Čekanje dozvole za rad"),
        ReviewPhase.Repair => L("Popravka"),
        ReviewPhase.Restoration => L("Vraćanje napajanja posle popravke"),
        _ => L("Bez naloga"),
    };

    public static OutageReview Create(OutageRow outage, OrderRow? order, DateTime now)
    {
        var end = outage.EndedAt ?? now;
        var points = new List<(ReviewPhase Phase, DateTime? At)>();
        if (order is not null)
        {
            DateTime? Logged(string start) => order.Log.Where(l => l.Text.StartsWith(start, StringComparison.Ordinal)).OrderBy(l => l.Time).Select(l => (DateTime?)l.Time).FirstOrDefault();
            var arrived = Logged(WorkOrders.LogArrived);
            points.Add((ReviewPhase.Reaction, order.CreatedAt));
            points.Add((ReviewPhase.Assignment, Logged(WorkOrders.LogAssigned)));
            points.Add((ReviewPhase.Departure, Logged(WorkOrders.LogDeparted)));
            // Without a request for permission, the crew is on the spot when the work begins.
            points.Add((ReviewPhase.Travel, arrived ?? order.StartedAt));
            if (arrived is not null) points.Add((ReviewPhase.Permission, order.StartedAt));
            points.Add((ReviewPhase.Repair, outage.RepairedAt ?? order.FinishedAt));
        }
        var phases = new List<PhaseTime>();
        var from = outage.StartedAt;
        foreach (var (phase, at) in points)
        {
            if (at is not { } t || t <= from) continue;
            var to = t < end ? t : end;
            phases.Add(new(phase, from, to));
            from = to;
            if (to >= end) break;
        }
        if (from < end) phases.Add(new(order is null ? ReviewPhase.NoOrder : phases.Count == 0 ? ReviewPhase.Reaction : Next(phases[^1].Phase, order, points), from, end));

        var back = outage.Stations.Where(s => s.To is not null).OrderBy(s => s.To).FirstOrDefault();
        var first = back?.To;
        return new(outage, order, phases, first, first is null ? 0 : outage.Stations.Where(s => s.To == first).Sum(s => s.Customers), outage.EndedAt is null);
    }

    /// <summary>The step that was going on after the last moment written down.</summary>
    private static ReviewPhase Next(ReviewPhase last, OrderRow order, List<(ReviewPhase Phase, DateTime? At)> points)
    {
        var after = points.SkipWhile(p => p.Phase != last).Skip(1).Select(p => p.Phase).ToList();
        return after.Count > 0 ? after[0] : ReviewPhase.Restoration;
    }
}

/// <summary>How long one step took in many outages.</summary>
public sealed record PhaseFigures(ReviewPhase Phase, int Count, TimeSpan Median, TimeSpan Average, TimeSpan Sum, double Share);

/// <summary>Outages of one feeder or one crew, and where their time went.</summary>
public sealed record ReviewGroup(string Name, int Count, TimeSpan MedianTotal, ReviewPhase? Slowest, TimeSpan SlowestMedian);

/// <summary>Where the time of the unplanned outages of a period went, step by step, and which feeders and crews took longest.</summary>
public sealed record OutageReviewReport(DateTime From, DateTime To, IReadOnlyList<OutageReview> Reviews, IReadOnlyList<PhaseFigures> Phases,
    IReadOnlyList<ReviewGroup> ByFeeder, IReadOnlyList<ReviewGroup> ByCrew, IReadOnlyList<ReviewGroup> ByMonth)
{
    public const int Longest = 15;
    public IEnumerable<OutageReview> LongestReviews => Reviews.OrderByDescending(r => r.Total).Take(Longest);

    public static OutageReviewReport Create(DateTime from, DateTime to, IReadOnlyList<OutageReview> reviews)
    {
        var all = reviews.SelectMany(r => r.Phases).ToList();
        var sum = all.Aggregate(TimeSpan.Zero, (t, p) => t + p.Length);
        var phases = all.GroupBy(p => p.Phase).OrderBy(g => g.Key).Select(g =>
        {
            var lengths = g.Select(p => p.Length).ToList();
            var total = lengths.Aggregate(TimeSpan.Zero, (t, l) => t + l);
            return new PhaseFigures(g.Key, lengths.Count, Median(lengths), total / lengths.Count, total, sum > TimeSpan.Zero ? total / sum : 0);
        }).ToList();
        return new(from, to, reviews, phases,
            Groups(reviews.Where(r => r.Outage.Feeder != "").GroupBy(r => r.Outage.Feeder, StringComparer.OrdinalIgnoreCase), id => L($"Izvod {id}")),
            Groups(reviews.Where(r => r.Crew != "").GroupBy(r => r.Crew), name => name),
            [.. Groups(reviews.GroupBy(r => r.Outage.StartedAt.ToString("yyyy-MM")), month => $"{month[5..]}.{month[..4]}.").OrderBy(g => g.Name[3..] + g.Name[..2])]);
    }

    private static List<ReviewGroup> Groups(IEnumerable<IGrouping<string, OutageReview>> groups, Func<string, string> name) =>
    [
        .. groups.Select(g =>
        {
            var slowest = g.SelectMany(r => r.Phases).GroupBy(p => p.Phase).Select(p => (Phase: p.Key, Median: Median([.. p.Select(x => x.Length)]))).MaxBy(p => p.Median);
            return new ReviewGroup(name(g.Key), g.Count(), Median([.. g.Select(r => r.Total)]), slowest.Median > TimeSpan.Zero ? slowest.Phase : null, slowest.Median);
        }).OrderByDescending(g => g.MedianTotal),
    ];

    public static TimeSpan Median(IReadOnlyList<TimeSpan> values)
    {
        if (values.Count == 0) return TimeSpan.Zero;
        var sorted = values.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    public TimeSpan MedianTotal => Median([.. Reviews.Select(r => r.Total)]);
    public PhaseFigures? Biggest => Phases.MaxBy(p => p.Share);
}
