namespace SmartGrid.Core.Learning;

/// <summary>When an outage that people wrote down really began and ended, by the meters.</summary>
/// <param name="From">As it is written.</param>
/// <param name="RealFrom">The middle of what the meters say.</param>
public sealed record ClockFix(int Outage, string Station, DateTime From, DateTime To, DateTime RealFrom, DateTime RealTo, int Meters)
{
    /// <summary>Longer by so much; negative when it was shorter.</summary>
    public TimeSpan Change => RealTo - RealFrom - (To - From);
}

/// <summary>An outage in the low-voltage network is entered by hand, usually when the first customer calls. The meters know it better.</summary>
public static class OutageClock
{
    public const int LeastMeters = 3;
    public static readonly TimeSpan Differs = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(2), Around = TimeSpan.FromMinutes(30);

    /// <param name="losses">Of the meters at the place of the outage.</param>
    /// <returns>Null when the meters agree with what is written or too few of them agree with each other.</returns>
    public static ClockFix? Of(int outage, string station, DateTime from, DateTime to, IEnumerable<MeterLoss> losses)
    {
        var own = losses.Where(l => l.On is { } on && l.Off <= to + Around && on >= from - Around).OrderBy(l => l.Off).ToList();
        // Several outages may fall into that time. The one that most meters share is meant.
        var best = own.Select(first => own.Where(l => l.Off >= first.Off && l.Off - first.Off <= Together).DistinctBy(l => l.Number).ToList()).MaxBy(g => g.Count);
        if (best is not { Count: >= LeastMeters }) return null;
        var (off, on) = (best[best.Count / 2].Off, best.Select(l => l.On!.Value).Order().ElementAt(best.Count / 2));
        // Returns that are far apart are several repairs, and then one end is not the truth either.
        if (best.Count(l => (l.On!.Value - on).Duration() <= Around) * 2 <= best.Count || on <= off) return null;
        return (off - from).Duration() < Differs && (on - to).Duration() < Differs ? null : new(outage, station, from, to, off, on, best.Count);
    }
}
