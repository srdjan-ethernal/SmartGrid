namespace SmartGrid.Core.Learning;

/// <summary>A piece of equipment as the search for a common cause sees it.</summary>
/// <param name="Exposure">Years in service within the period, times the length of a line when all lengths are known.</param>
/// <param name="Failures">Its own, within the period.</param>
public sealed record PatternItem(int Id, string Code, AssetKind Kind, string Manufacturer, string Type, int? Year, double Exposure, int Failures, int Customers);

/// <summary>What pieces of equipment that fail have in common and the others have not.</summary>
/// <param name="Manufacturer">Empty when it is not part of the pattern, as is <paramref name="Type"/>.</param>
/// <param name="FirstYear">Beginning of the five years in which they were installed, null when it is not part of the pattern.</param>
/// <param name="Failed">Of <paramref name="Items"/> in the group.</param>
/// <param name="Times">How many times more often they fail than the others of the same kind; null when none of the others has failed.</param>
/// <param name="Waiting">Those of the group that have not failed yet, with the most customers first.</param>
public sealed record FaultPattern(AssetKind Kind, string Manufacturer, string Type, int? FirstYear, int Items, int Failed, int Others, int OthersFailed, double? Times, IReadOnlyList<PatternItem> Waiting)
{
    public int LastYear => (FirstYear ?? 0) + FaultPatterns.Band - 1;
    public string Key => $"{Kind}:{Manufacturer}:{Type}:{FirstYear}".ToUpperInvariant();
}

/// <summary>
/// Looks for a manufacturer, a type or an age whose equipment fails more often than the rest of the same kind. It counts pieces that have
/// failed, not faults, so that one bad cable does not blame its whole series, and it takes a group only when chance alone would
/// hardly make it, with regard to how many groups were tried. It shows where to look, it does not prove the cause.
/// </summary>
public static class FaultPatterns
{
    public const int Band = 5, LeastFailed = 3, LeastItems = 3;
    public const double LeastTimes = 2, Chance = 0.05;

    public static IReadOnlyList<FaultPattern> Find(IEnumerable<PatternItem> items) => [.. items.Where(i => i.Exposure > 0).GroupBy(i => i.Kind).OrderBy(g => g.Key).SelectMany(g => OfKind(g.Key, [.. g]))];

    private static List<FaultPattern> OfKind(AssetKind kind, List<PatternItem> all)
    {
        var failed = all.Count(i => i.Failures > 0);
        if (failed < LeastFailed) return [];
        var exposure = all.Sum(i => i.Exposure);
        // Every combination of the three traits. A piece without a trait is in no group that uses it, only among the others.
        var groups = Enumerable.Range(1, 7).SelectMany(traits => all.Where(i => ((traits & 1) == 0 || i.Manufacturer != "") && ((traits & 2) == 0 || i.Type != "") && ((traits & 4) == 0 || i.Year is not null))
                .GroupBy(i => (Maker: (traits & 1) == 0 ? "" : i.Manufacturer.ToUpperInvariant(), Type: (traits & 2) == 0 ? "" : i.Type.ToUpperInvariant(), Year: (traits & 4) == 0 ? null : i.Year / Band * Band)))
            .Select(g => (g.Key, Items: g.ToList())).Where(g => g.Items.Count >= LeastItems && all.Count - g.Items.Count >= LeastItems).ToList();
        var tried = Tried([.. groups.DistinctBy(g => string.Join(",", g.Items.Select(i => i.Id).Order())).Select(g => Tail(failed, Math.Min(failed, g.Items.Count), g.Items.Sum(i => i.Exposure) / exposure))]);
        var found = new List<(double P, int Traits, FaultPattern Pattern, HashSet<int> Ids)>();
        foreach (var (key, mine) in groups)
        {
            var hit = mine.Count(i => i.Failures > 0);
            if (hit < LeastFailed) continue;
            var share = mine.Sum(i => i.Exposure) / exposure;
            var p = Tail(failed, hit, share) * tried;
            double? times = failed == hit ? null : hit / share / ((failed - hit) / (1 - share));
            if (p > Chance || times < LeastTimes) continue;
            found.Add((p, (key.Maker != "" ? 1 : 0) + (key.Type != "" ? 1 : 0) + (key.Year is null ? 0 : 1), new(kind, key.Maker == "" ? "" : mine[0].Manufacturer, key.Type == "" ? "" : mine[0].Type, key.Year, mine.Count, hit,
                all.Count - mine.Count, failed - hit, times, [.. mine.Where(i => i.Failures == 0).OrderByDescending(i => i.Customers).ThenBy(i => i.Code)]), [.. mine.Select(i => i.Id)]));
        }
        // The same pieces under another name, or a part of them, are not another discovery.
        var chosen = new List<(FaultPattern Pattern, HashSet<int> Ids)>();
        foreach (var f in found.OrderBy(f => f.P).ThenBy(f => f.Traits))
            if (chosen.All(c => c.Ids.Intersect(f.Ids).Count() * 2 < Math.Min(c.Ids.Count, f.Ids.Count))) chosen.Add((f.Pattern, f.Ids));
        return [.. chosen.Select(c => c.Pattern)];
    }

    /// <summary>
    /// By how much the chance of each group has to be multiplied because many were tried (Tarone 1990): a group too small to stand out even
    /// if all of it had failed was not really tried.
    /// </summary>
    /// <param name="least">The smallest probability each group could reach.</param>
    private static int Tried(IReadOnlyList<double> least)
    {
        var k = 1;
        while (least.Count(p => p <= Chance / k) > k) k++;
        return k;
    }

    /// <summary>Probability that at least <paramref name="k"/> of <paramref name="n"/> fall into a group that has this share of all.</summary>
    public static double Tail(int n, int k, double share)
    {
        if (share >= 1) return 1;
        var (sum, log) = (0.0, 0.0);
        for (var i = 1; i <= k; i++) log += Math.Log(n - k + i) - Math.Log(i);
        for (var i = k; i <= n; i++)
        {
            sum += Math.Exp(log + i * Math.Log(share) + (n - i) * Math.Log(1 - share));
            log += Math.Log(n - i) - Math.Log(i + 1);
            if (i == n) break;
        }
        return Math.Min(1, sum);
    }
}
