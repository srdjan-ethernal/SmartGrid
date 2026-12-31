using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A finished outage that resembles the present one.</summary>
/// <param name="Same">In what it is the same.</param>
/// <param name="Work">From the beginning of the repair to the end of the outage, null when nobody wrote it down.</param>
public sealed record SimilarFault(int Outage, DateTime At, OutageCause Cause, TimeSpan Length, TimeSpan? Work, int Likeness, IReadOnlyList<string> Same, string Result);

/// <param name="Cases">Repairs that needed it, of those that wrote any material down.</param>
/// <param name="OnHand">In the warehouse, null when it is not on its list.</param>
public sealed record TakeAlong(string Name, double Quantity, string Unit, int Cases, double? OnHand)
{
    public bool Missing => OnHand is { } on && on < Quantity;
}

/// <summary>What similar faults of the past say about this one. Counted, not learned: every number can be traced to its cases.</summary>
/// <param name="Compared">The similar faults the figures below come from.</param>
/// <param name="Cause">The most frequent known cause among them, when at least half of them have it.</param>
/// <param name="Length">The middle one.</param>
public sealed record FaultMemoryView(int Compared, IReadOnlyList<SimilarFault> Nearest, (OutageCause Cause, int Count, int Known)? Cause, TimeSpan? Length, TimeSpan? Work, IReadOnlyList<TakeAlong> Take);

public static class FaultMemory
{
    public const int Years = 5, Shown = 5, MostCompared = 15, LeastCases = 3;
    /// <summary>Below this two faults have too little in common.</summary>
    private const int LeastLikeness = 3;
    private const int SeasonDays = 45;

    public static async Task<FaultMemoryView?> FindAsync(DmsDb db, GridEngine engine, OutageRow outage)
    {
        if (outage.PlannedOrderId is not null || outage.Cause == OutageCause.Planned) return null;
        var (scope, since, id) = (outage.Scope, outage.StartedAt.AddYears(-Years), outage.Id);
        var rows = await db.Outages.AsNoTracking()
            .Where(o => o.Scope == scope && o.Id != id && o.Origin == outage.Origin && o.EndedAt != null && o.StartedAt >= since && o.StartedAt < outage.StartedAt
                && o.PlannedOrderId == null && o.Cause != OutageCause.Planned)
            .Select(o => new { o.Id, o.Device, o.Feeder, o.Section, o.LowFeeder, o.Cause, o.StartedAt, EndedAt = o.EndedAt!.Value }).ToListAsync();
        var overhead = IsOverhead(engine.Model, outage.Section);
        List<(int Id, int Likeness, List<string> Same)> alike = [];
        foreach (var o in rows)
        {
            List<string> same = [];
            var points = 0;
            void Add(bool holds, int worth, string what) { if (holds) { points += worth; same.Add(what); } }
            Add(outage.Section is not null && o.Section == outage.Section, 4, L("deonica"));
            Add(outage.Origin == OutageOrigin.Reported && o.Device == outage.Device, 4, outage.LowFeeder != "" && o.LowFeeder == outage.LowFeeder ? L("stanica i izvod 0,4 kV") : L("stanica"));
            Add(outage.Feeder != "" && o.Feeder == outage.Feeder, 2, L("izvod"));
            Add(outage.Cause != OutageCause.Unknown && o.Cause == outage.Cause, 2, L("uzrok"));
            Add(overhead is not null && IsOverhead(engine.Model, o.Section) == overhead, 1, overhead == true ? L("nadzemni vod") : L("kabl"));
            Add(SameSeason(o.StartedAt, outage.StartedAt), 1, L("doba godine"));
            if (points >= LeastLikeness) alike.Add((o.Id, points, same));
        }
        if (alike.Count == 0) return null;
        var byId = rows.ToDictionary(r => r.Id);
        var chosen = alike.OrderByDescending(a => a.Likeness).ThenByDescending(a => byId[a.Id].StartedAt).Take(MostCompared).ToList();
        var ids = chosen.Select(c => c.Id).ToList();
        var orders = (await db.Orders.AsNoTracking().Include(o => o.Materials).Where(o => o.Scope == scope && o.OutageId != null && ids.Contains(o.OutageId.Value) && o.Status == OrderStatus.Done).ToListAsync())
            .ToLookup(o => o.OutageId!.Value);

        var similar = chosen.Select(c =>
        {
            var o = byId[c.Id];
            var work = orders[c.Id].Where(x => x.StartedAt >= o.StartedAt && x.StartedAt <= o.EndedAt).Min(x => x.StartedAt);
            return new SimilarFault(c.Id, o.StartedAt, o.Cause, o.EndedAt - o.StartedAt, work is { } w ? o.EndedAt - w : null, c.Likeness, c.Same,
                string.Join(" ", orders[c.Id].Where(x => x.Kind == OrderKind.Repair && x.Result != "").OrderBy(x => x.Id).Select(x => x.Result)));
        }).ToList();

        var known = similar.Where(s => s.Cause != OutageCause.Unknown).ToList();
        var most = known.GroupBy(s => s.Cause).OrderByDescending(g => g.Count()).FirstOrDefault();
        (OutageCause, int, int)? cause = most is not null && known.Count >= LeastCases && most.Count() * 2 >= known.Count ? (most.Key, most.Count(), known.Count) : null;
        var lengths = similar.Where(s => s.Length > GridEngine.SustainedInterruption).Select(s => s.Length).ToList();
        var works = similar.Where(s => s.Work is not null).Select(s => s.Work!.Value).ToList();

        var stock = (await db.StockItems.AsNoTracking().Select(i => new { i.Id, i.Name, i.Quantity }).ToListAsync());
        // The same thing written in one repair twice is one case.
        var used = ids.Select(i => orders[i].SelectMany(x => x.Materials).GroupBy(m => m.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Quantity: g.Sum(m => m.Quantity), g.First().Unit, Item: g.Select(m => m.StockItemId).FirstOrDefault(x => x is not null))).ToList()).Where(l => l.Count > 0).ToList();
        var take = used.SelectMany(l => l).GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 2 || used.Count == 1 && chosen[0].Likeness >= 4)
            .Select(g => new TakeAlong(g.First().Name, Middle([.. g.Select(m => m.Quantity)]), g.First().Unit, g.Count(),
                stock.FirstOrDefault(i => g.Any(m => m.Item == i.Id) || string.Equals(i.Name, g.Key, StringComparison.OrdinalIgnoreCase))?.Quantity))
            .OrderByDescending(t => t.Cases).ThenBy(t => t.Name).Take(8).ToList();

        return new(similar.Count, [.. similar.Take(Shown)], cause, lengths.Count >= LeastCases ? TimeSpan.FromMinutes(Middle([.. lengths.Select(l => l.TotalMinutes)])) : null,
            works.Count >= LeastCases ? TimeSpan.FromMinutes(Middle([.. works.Select(l => l.TotalMinutes)])) : null, take);
    }

    /// <returns>Null when the section is not known any more.</returns>
    private static bool? IsOverhead(GridModel model, string? section) =>
        section is not null && model.Branches.FirstOrDefault(b => b.Id == section) is { } branch ? FaultRisks.LooksOverhead(branch.Cable.Name) : null;

    private static bool SameSeason(DateTime a, DateTime b)
    {
        var apart = Math.Abs(a.DayOfYear - b.DayOfYear);
        return Math.Min(apart, 365 - apart) <= SeasonDays;
    }

    private static double Middle(List<double> values)
    {
        values.Sort();
        var n = values.Count;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
    }
}
