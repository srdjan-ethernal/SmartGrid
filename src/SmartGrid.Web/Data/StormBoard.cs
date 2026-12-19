using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Components.Grid;

namespace SmartGrid.Web.Data;

/// <param name="Rank">1 for the outage to deal with first.</param>
/// <param name="KeyDark">Important customers in the dark, by name.</param>
/// <param name="Order">Its active order, if there is one.</param>
public sealed record StormOutage(OutageRow Outage, int Rank, double Score, IReadOnlyList<KeyCustomerRow> KeyDark, OrderRow? Order, string Why);

/// <param name="Crew">The crew that could be there first among those not yet proposed elsewhere; null when none can be told.</param>
public sealed record StormAssignment(OrderRow Order, StormOutage? Outage, CrewOption? Crew);

/// <summary>
/// Many outages at once: which to deal with first, and which crew to send where. Important customers come first, then
/// the outages with more customers that have lasted longer. Each crew is proposed for one order at most.
/// </summary>
public sealed record StormBoard(DateTime Now, IReadOnlyList<StormOutage> Outages, IReadOnlyList<StormAssignment> Proposal,
    int CustomersOut, int KeyDark, int FreeCrews, int CrewsTotal, double SpeedKmh, int SpeedSamples)
{
    /// <summary>From this many outages at once the list of outages points to the board.</summary>
    public const int Many = 3;

    public int Unassigned => Proposal.Count;
    public IEnumerable<StormAssignment> Proposed => Proposal.Where(p => p.Crew is not null);

    /// <summary>How much an important customer in the dark weighs, in customers.</summary>
    public static int Weight(KeyCustomerKind kind) => kind switch
    {
        KeyCustomerKind.Health => 5000,
        KeyCustomerKind.Water or KeyCustomerKind.Heating => 3000,
        KeyCustomerKind.Care => 2000,
        KeyCustomerKind.School or KeyCustomerKind.Industry => 500,
        _ => 300,
    };

    public static StormBoard Create(GridModel model, DateTime now, IEnumerable<OutageRow> running, IEnumerable<KeyCustomerRow> keyCustomers,
        CrewMarks marks, (double Kmh, int Samples) speed, IEnumerable<OrderRow> active)
    {
        var orders = active.Where(o => o.IsActive).ToList();
        var key = keyCustomers.ToLookup(k => k.Station);
        var scored = running.Where(o => o.EndedAt is null && !StuckWork.IsPlanned(o)).Select(o =>
        {
            var dark = o.Stations.Where(s => s.To is null).Select(s => s.Station).Distinct().SelectMany(s => key[s]).ToList();
            var hours = Math.Max(0, (now - o.StartedAt).TotalHours);
            var score = o.CustomersOut * (1 + hours / 2) + dark.Sum(k => Weight(k.Kind));
            var why = new List<string>();
            if (dark.Count > 0)
            {
                var names = string.Join(", ", dark.Select(k => k.Name));
                why.Add(L($"bez napona: {names}"));
            }
            why.Add(L($"{o.CustomersOut:N0} potrošača"));
            why.Add(L($"traje {OutageReviewBars.Minutes(now - o.StartedAt)}"));
            var order = orders.Where(x => x.OutageId == o.Id).OrderBy(x => x.Kind != OrderKind.Repair).ThenBy(x => x.Id).FirstOrDefault();
            return (Outage: o, Score: score, Dark: dark, Order: order, Why: string.Join("; ", why));
        }).OrderByDescending(x => x.Score).ThenBy(x => x.Outage.StartedAt).ToList();
        var ranked = scored.Select((x, i) => new StormOutage(x.Outage, i + 1, x.Score, x.Dark, x.Order, x.Why)).ToList();
        var byOutage = ranked.ToDictionary(r => r.Outage.Id);

        // Orders waiting for a crew: those of the outages by their rank, then other urgent repairs.
        var waiting = orders.Where(o => o is { Status: OrderStatus.Open, CrewId: null }
                && ((o.OutageId is { } id && byOutage.ContainsKey(id)) || (o.Kind == OrderKind.Repair && o.Priority >= OrderPriority.High)))
            .OrderBy(o => o.OutageId is { } id && byOutage.TryGetValue(id, out var r) ? r.Rank : int.MaxValue)
            .ThenByDescending(o => o.Priority).ThenBy(o => o.CreatedAt).ToList();
        var taken = new HashSet<int>();
        var proposal = new List<StormAssignment>();
        foreach (var order in waiting)
        {
            var left = marks with { Crews = [.. marks.Crews.Where(c => !taken.Contains(c.Crew.Id))] };
            var best = CrewAdvice.Create(model, left, order, now, speed)?.Best;
            if (best is not null) taken.Add(best.Crew.Crew.Id);
            proposal.Add(new(order, order.OutageId is { } id ? byOutage.GetValueOrDefault(id) : null, best));
        }
        return new(now, ranked, proposal, ranked.Sum(r => r.Outage.CustomersOut), ranked.Sum(r => r.KeyDark.Count),
            marks.Crews.Count(c => c.Free), marks.Crews.Count, speed.Kmh, speed.Samples);
    }

    public static async Task<StormBoard> LoadAsync(GridEngine engine, OutageReports outages, WorkOrders orders, IDbContextFactory<DmsDb> factory)
    {
        var running = await outages.RunningAsync(engine.Scope);
        var stations = running.SelectMany(o => o.Stations.Where(s => s.To is null).Select(s => s.Station)).Distinct().ToList();
        await using var db = await factory.CreateDbContextAsync();
        var key = stations.Count == 0 ? [] : await db.KeyCustomers.AsNoTracking().Where(k => stations.Contains(k.Station)).ToListAsync();
        var (marks, speed, active) = await orders.CrewPictureAsync();
        return Create(engine.Model, engine.Snapshot.Time, running, key, marks, speed, active);
    }
}
