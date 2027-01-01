namespace SmartGrid.Core.Learning;

/// <summary>Finished preventive work at a place.</summary>
/// <param name="Kind">What was done, as people call it.</param>
public sealed record DoneWork(int Id, string Place, string Kind, DateTime At);

/// <summary>What became of one work.</summary>
/// <param name="Before">Faults in the year before it, or in the part of it that is known.</param>
/// <param name="After">Faults since then, for a year at most.</param>
/// <param name="Expected">So many had similar places where nothing was done.</param>
public sealed record WorkOutcome(DoneWork Work, int Before, int After, double Expected, int DaysAfter);

public enum EffectVerdict { NotSeen, Fewer, More }

/// <summary>All works of one kind together.</summary>
public sealed record WorkEffect(string Kind, IReadOnlyList<WorkOutcome> Works, int Before, int After, double Expected, EffectVerdict Verdict)
{
    /// <summary>Places where a fault came after the work, the most first.</summary>
    public IEnumerable<WorkOutcome> Returned => Works.Where(w => w.After > 0).OrderByDescending(w => w.After).ThenByDescending(w => w.Work.At);
}

/// <summary>
/// Work is done where faults were, and after a bad year a better one comes by itself. So each place is compared with others that had the same
/// number of faults in the same time, and where no such work was done. Only the difference from them can be thanks to the work.
/// </summary>
public static class WorkEffects
{
    public const int Year = 365, LeastBefore = 180, LeastAfter = 90, LeastWorks = 5, LeastOthers = 3;
    /// <summary>More than so many faults in a year is one group, there are too few such places.</summary>
    private const int Most = 3;

    /// <param name="faults">By place; places that never failed have to be there as well.</param>
    /// <param name="since">From when faults are written down.</param>
    public static IReadOnlyList<WorkEffect> Find(IEnumerable<DoneWork> works, IReadOnlyDictionary<string, IReadOnlyList<DateTime>> faults, DateTime since, DateTime now)
    {
        var all = works.Where(w => faults.ContainsKey(w.Place) && w.At <= now).ToList();
        var byPlace = all.ToLookup(w => w.Place, w => w.At);
        List<WorkOutcome> found = [];
        foreach (var w in all)
        {
            var from = w.At.AddDays(-Year) > since ? w.At.AddDays(-Year) : since;
            // From the next work at the same place on, nobody could say which of them helped.
            var next = byPlace[w.Place].Where(t => t > w.At).DefaultIfEmpty(now).Min();
            var to = new[] { w.At.AddDays(Year), next, now }.Min();
            if ((w.At - from).TotalDays < LeastBefore || (to - w.At).TotalDays < LeastAfter) continue;
            int In(string place, DateTime a, DateTime b) => faults[place].Count(t => t >= a && t < b);
            var before = In(w.Place, from, w.At);
            var others = faults.Keys.Where(p => p != w.Place && !byPlace[p].Any(t => t >= from && t < to) && Math.Min(In(p, from, w.At), Most) == Math.Min(before, Most)).ToList();
            if (others.Count < LeastOthers) continue;
            // Half a fault more, so that a few places without any do not promise that there will never be one.
            var expected = (others.Sum(p => In(p, w.At, to)) + 0.5) / (others.Count + 0.5);
            found.Add(new(w, before, In(w.Place, w.At, to), expected, (int)(to - w.At).TotalDays));
        }
        return [.. found.GroupBy(o => o.Work.Kind).Where(g => g.Count() >= LeastWorks).Select(g =>
        {
            var (after, expected) = (g.Sum(o => o.After), g.Sum(o => o.Expected));
            var verdict = Poisson.AtMost(after, expected) < 0.05 ? EffectVerdict.Fewer : Poisson.AtLeast(after, expected) < 0.05 ? EffectVerdict.More : EffectVerdict.NotSeen;
            return new WorkEffect(g.Key, [.. g], g.Sum(o => o.Before), after, expected, verdict);
        }).OrderByDescending(e => e.Works.Count)];
    }
}
