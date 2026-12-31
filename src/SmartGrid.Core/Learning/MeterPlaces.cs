namespace SmartGrid.Core.Learning;

/// <summary>A moment when these stations lost their supply.</summary>
public sealed record DarkMoment(DateTime From, DateTime To, IReadOnlySet<string> Stations);

/// <summary>A meter that loses its supply together with other stations than the one it is written under.</summary>
/// <param name="Places">Where it may be; more than one when these stations have always lost supply together.</param>
/// <param name="Agree">Outages of that place which the meter reported.</param>
/// <param name="Silent">Outages of its own station which it did not report.</param>
/// <param name="Strange">Outages it reported although its own station had supply.</param>
public sealed record MisplacedMeter(string Number, string Station, string LowFeeder, IReadOnlyList<string> Places, int Agree, int Silent, int Strange);

/// <summary>
/// Which station a meter hangs on, from when it reported that its supply was gone. The station that explains most of the reports with the
/// fewest contradictions is the likely one; the one from the list is doubted only when it is worse by two outages.
/// </summary>
public static class MeterPlaces
{
    public const int LeastAgree = 2, LeastWorse = 2;
    /// <summary>A report belongs to an outage when it comes so long before or after its beginning.</summary>
    public static readonly TimeSpan Before = TimeSpan.FromMinutes(2), After = TimeSpan.FromMinutes(10);

    /// <summary>Interruptions that began together are one moment, because the meter cannot tell which of them it belongs to.</summary>
    public static IReadOnlyList<DarkMoment> Moments(IEnumerable<(string Station, DateTime From)> interruptions)
    {
        var moments = new List<(DateTime From, DateTime To, HashSet<string> Stations)>();
        foreach (var (station, from) in interruptions.OrderBy(i => i.From))
        {
            if (moments.Count > 0 && from - moments[^1].To <= Before + After)
            {
                moments[^1].Stations.Add(station);
                moments[^1] = moments[^1] with { To = from };
            }
            else moments.Add((from, from, new(StringComparer.OrdinalIgnoreCase) { station }));
        }
        return [.. moments.Select(m => new DarkMoment(m.From, m.To, m.Stations))];
    }

    public static bool Belongs(DarkMoment m, DateTime off) => off >= m.From - Before && off <= m.To + After;

    /// <param name="off">When the meter reported that its supply was gone.</param>
    public static MisplacedMeter? Judge(string number, string station, string lowFeeder, IReadOnlyList<DateTime> off, IReadOnlyList<DarkMoment> moments)
    {
        var hits = moments.Where(m => off.Any(t => Belongs(m, t))).ToHashSet();
        if (hits.Count < LeastAgree) return null;
        var best = hits.SelectMany(m => m.Stations).Distinct(StringComparer.OrdinalIgnoreCase).Select(s => (Station: s, Count: Of(s))).GroupBy(x => x.Count.Silent + x.Count.Strange).OrderBy(g => g.Key).First();
        var mine = Of(station);
        var places = best.OrderByDescending(x => x.Count.Agree).ThenBy(x => x.Station, StringComparer.OrdinalIgnoreCase).ToList();
        var agree = places[0].Count.Agree;
        if (agree < LeastAgree || mine.Strange == 0 || mine.Silent + mine.Strange - best.Key < LeastWorse || best.Key * 3 > agree) return null;
        return new(number, station, lowFeeder, [.. places.Where(p => p.Count.Agree == agree).Select(p => p.Station)], agree, mine.Silent, mine.Strange);

        (int Agree, int Silent, int Strange) Of(string s)
        {
            var (own, explained) = (moments.Count(m => m.Stations.Contains(s)), hits.Count(m => m.Stations.Contains(s)));
            return (explained, own - explained, hits.Count - explained);
        }
    }
}
