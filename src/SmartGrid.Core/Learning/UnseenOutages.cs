namespace SmartGrid.Core.Learning;

/// <summary>A meter that lost its supply, and when it came back; null while it has not reported that.</summary>
public sealed record MeterLoss(string Number, string Station, string LowFeeder, DateTime Off, DateTime? On);

/// <summary>A time when customers of a station had no supply and it is written down.</summary>
/// <param name="LowFeeder">Empty for the whole station.</param>
public sealed record KnownLoss(string Station, string LowFeeder, DateTime From, DateTime To);

/// <param name="LowFeeder">All the meters are on this 0.4 kV feeder; empty when they are on several or it is not known.</param>
/// <param name="Known">Meters there are at that place.</param>
public sealed record UnseenOutage(string Station, string LowFeeder, DateTime From, DateTime To, int Meters, int Known);

/// <summary>
/// Outages that the meters saw and nobody wrote down. Several neighbours must lose the supply together: one meter alone is a fuse in a house.
/// </summary>
public static class UnseenOutages
{
    public const int LeastMeters = 3;
    public const double LeastShare = 0.3;
    private static readonly TimeSpan Together = TimeSpan.FromMinutes(2), Around = TimeSpan.FromMinutes(10);

    /// <param name="meters">How many there are, by station and 0.4 kV feeder.</param>
    public static IReadOnlyList<UnseenOutage> Find(IEnumerable<MeterLoss> losses, IReadOnlyDictionary<(string Station, string LowFeeder), int> meters, IEnumerable<KnownLoss> known)
    {
        var written = known.ToLookup(k => k.Station, StringComparer.OrdinalIgnoreCase);
        var all = meters.GroupBy(m => m.Key.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(m => m.Value), StringComparer.OrdinalIgnoreCase);
        List<UnseenOutage> found = [];
        foreach (var station in losses.GroupBy(l => l.Station, StringComparer.OrdinalIgnoreCase))
        {
            List<MeterLoss> group = [];
            foreach (var loss in station.OrderBy(l => l.Off))
            {
                if (group.Count > 0 && loss.Off - group[^1].Off > Together) { Judge(group); group = []; }
                group.Add(loss);
            }
            Judge(group);
        }
        return [.. found.OrderByDescending(f => f.From).ThenBy(f => f.Station, StringComparer.Ordinal)];

        void Judge(List<MeterLoss> group)
        {
            var own = group.DistinctBy(l => l.Number).ToList();
            var back = own.Where(l => l.On is not null).Select(l => l.On!.Value).Order().ToList();
            // Without the return there is no length, and what still lasts is shown elsewhere.
            if (own.Count < LeastMeters || back.Count * 2 <= own.Count) return;
            var (from, to) = (own[own.Count / 2].Off, back[back.Count / 2]);
            if (to - from <= GridEngine.SustainedInterruption) return;
            var (place, feeder) = (own[0].Station, own.Select(l => l.LowFeeder).Distinct().Count() == 1 ? own[0].LowFeeder : "");
            var there = feeder != "" ? meters.GetValueOrDefault((place, feeder)) : all.GetValueOrDefault(place);
            if (there == 0 || own.Count < LeastShare * there) return;
            if (written[place].Any(k => (k.LowFeeder == "" || feeder == "" || k.LowFeeder == feeder) && k.From <= to + Around && k.To >= from - Around)) return;
            found.Add(new(place, feeder, from, to, own.Count, there));
        }
    }
}
