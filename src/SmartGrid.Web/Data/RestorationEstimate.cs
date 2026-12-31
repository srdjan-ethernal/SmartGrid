using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A finished unplanned outage, as much as the estimate needs from it.</summary>
/// <param name="WorkFrom">From the trip until the crew began to work, null when no crew worked on it.</param>
public sealed record PastOutage(OutageOrigin Origin, OutageCause Cause, TimeSpan Duration, TimeSpan? WorkFrom)
{
    public DateTime StartedAt { get; init; }
}

/// <summary>
/// When the supply is likely to be back, from the past outages of the same kind that had already lasted as long as
/// this one: half of them ended before <see cref="Expected"/>, a quarter before <see cref="Early"/>, three quarters
/// before <see cref="Late"/>. Once the crew works, only the time after the beginning of the repair counts.
/// </summary>
/// <param name="Samples">Past outages the estimate stands on.</param>
/// <param name="Basis">Which outages they were, in words.</param>
/// <param name="Note">What the estimate cannot know, such as a crew that has not left yet.</param>
public sealed record RestorationEstimate(DateTime Expected, DateTime Early, DateTime Late, int Samples, string Basis, string Note)
{
    public const int MinSamples = 5;
    /// <summary>How such estimates have turned out, null with too few past outages.</summary>
    public EstimateCheck? Proof { get; init; }
    /// <summary>How far back the history goes.</summary>
    public const int Years = 2;

    public string Text
    {
        get
        {
            var day = Expected.Date != Early.Date || Expected.Date != Late.Date ? $" ({ShowShort(Expected)})" : "";
            return L($"oko {Expected:HH:mm}{day}, najverovatnije između {Early:HH:mm} i {Late:HH:mm}");
        }
    }

    public static RestorationEstimate? Create(OutageRow outage, OrderRow? order, IReadOnlyList<PastOutage> history, DateTime now, EstimateCheck? check = null)
    {
        if (outage.EndedAt is not null || outage.Cause == OutageCause.Planned || outage.PlannedOrderId is not null) return null;
        var elapsed = now - outage.StartedAt;
        var note = order switch
        {
            null or { Status: OrderStatus.Open } => L("Ekipa još nije poslata, pa procena važi ako krene odmah."),
            { Status: OrderStatus.Assigned } => L("Ekipa je dodeljena, ali još nije krenula."),
            { Status: OrderStatus.EnRoute } => L("Ekipa je na putu."),
            { Status: OrderStatus.Working } => L("Ekipa radi."),
            _ => "",
        };
        var sets = new List<(string Basis, IEnumerable<PastOutage> Outages)>();
        if (outage.Cause != OutageCause.Unknown)
            sets.Add((L($"{Origin(outage.Origin)}, uzrok {outage.Cause.Text().ToLowerInvariant()}"), history.Where(h => h.Origin == outage.Origin && h.Cause == outage.Cause)));
        sets.Add((Origin(outage.Origin), history.Where(h => h.Origin == outage.Origin)));
        sets.Add((L("svi neplanirani prekidi"), history));

        // Once the crew works, the past repairs say more than the past outages as a whole.
        if (order is { Status: OrderStatus.Working, StartedAt: { } work })
        {
            var working = now - work;
            foreach (var (basis, outages) in sets)
                if (Remaining(outages.Where(h => h.WorkFrom is not null).Select(h => h.Duration - h.WorkFrom!.Value), working) is { } left)
                    return Make(left, L($"{basis}, od početka popravke"));
        }
        foreach (var (basis, outages) in sets)
            if (Remaining(outages.Select(h => h.Duration), elapsed) is { } left)
                return Make(left, basis, check);
        return null;

        RestorationEstimate Make(List<TimeSpan> left, string basis, EstimateCheck? proof = null)
        {
            var middle = Quantile(left, 0.5);
            var (expected, early, late) = proof is { Corrects: true } p ? (middle * p.Middle, middle * p.Low, middle * p.High) : (middle, Quantile(left, 0.25), Quantile(left, 0.75));
            return new(Round(now + expected), Round(now + early), Round(now + late), left.Count,
                L($"{left.Count} ranijih prekida iste vrste koji su trajali bar ovoliko ({basis}, poslednje {Years} godine)"), note) { Proof = proof };
        }
    }

    /// <summary>What was left of the past ones that had lasted at least as long; null when there are too few.</summary>
    private static List<TimeSpan>? Remaining(IEnumerable<TimeSpan> durations, TimeSpan already)
    {
        var left = durations.Where(d => d > already).Select(d => d - already).Order().ToList();
        return left.Count >= MinSamples ? left : null;
    }

    private static string Origin(OutageOrigin origin) => origin == OutageOrigin.Reported ? L("kvarovi u mreži 0,4 kV") : L("ispadi u srednjem naponu");

    private static TimeSpan Quantile(List<TimeSpan> sorted, double q)
    {
        var at = q * (sorted.Count - 1);
        var (low, high) = ((int)Math.Floor(at), (int)Math.Ceiling(at));
        return sorted[low] + (sorted[high] - sorted[low]) * (at - low);
    }

    /// <summary>To five minutes up: an estimate to the minute promises more than it knows.</summary>
    private static DateTime Round(DateTime t)
    {
        var step = TimeSpan.FromMinutes(5).Ticks;
        return new DateTime((t.Ticks + step - 1) / step * step, t.Kind);
    }
}
