namespace SmartGrid.Core.Learning;

/// <summary>A trip of protection. <paramref name="Refused"/> are attempts to close the breaker that did not bring the supply back.</summary>
/// <param name="To">Null while it lasts, and when its end was not seen.</param>
/// <param name="Repaired">The fault was repaired or found before the supply came back, so the return was not a try.</param>
public sealed record PastTrip(string Device, DateTime From, DateTime? To, bool Repaired, int Refused = 0);

/// <summary>How often the supply stayed when it was returned without a repair.</summary>
/// <param name="Others">The same on all other feeders.</param>
public sealed record ReturnOdds(int Tries, int Stayed, int Others, int OthersStayed)
{
    /// <summary>The feeder has enough of its own past. Otherwise only the others speak.</summary>
    public bool Own => Tries >= ReturnTries.LeastOwn;
    public double Share => Own ? (double)Stayed / Tries : (double)OthersStayed / Others;
}

/// <summary>Counts how returning the supply without a repair has ended before. It is a count and not a permission.</summary>
public static class ReturnTries
{
    public const int LeastOwn = 5, LeastOthers = 15;
    /// <summary>A trip so soon after the return says that the fault was still there.</summary>
    public static readonly TimeSpan SoonAfter = TimeSpan.FromMinutes(60);

    /// <returns>Null when too little has happened to say anything.</returns>
    public static ReturnOdds? Of(IReadOnlyList<PastTrip> trips, string device)
    {
        var (tries, stayed, others, othersStayed) = (0, 0, 0, 0);
        foreach (var feeder in trips.GroupBy(t => t.Device, StringComparer.OrdinalIgnoreCase))
        {
            var starts = feeder.Select(t => t.From).Order().ToList();
            var mine = string.Equals(feeder.Key, device, StringComparison.OrdinalIgnoreCase);
            foreach (var t in feeder)
            {
                var (count, held) = (t.Refused, 0);
                if (t is { Repaired: false, To: { } back })
                {
                    count++;
                    if (!starts.Any(s => s > t.From && s >= back && s - back <= SoonAfter)) held++;
                }
                if (mine) (tries, stayed) = (tries + count, stayed + held);
                else (others, othersStayed) = (others + count, othersStayed + held);
            }
        }
        return tries >= LeastOwn || others >= LeastOthers ? new(tries, stayed, others, othersStayed) : null;
    }
}
