using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Names">The important customers of this station.</param>
/// <param name="Usual">So many outages a station of this network had on average.</param>
/// <param name="Section">Where most of them came from, empty when they came from several places.</param>
public sealed record KeyTrouble(string Station, IReadOnlyList<string> Names, IReadOnlyList<int> Outages, double Usual, TimeSpan Dark, string Section, int FromSection);

/// <summary>Important customers that lose the supply more often than the others.</summary>
public static class KeyTroubles
{
    public const int Days = 365, Least = 3;
    private const double Chance = 0.01;

    public static async Task<IReadOnlyList<KeyTrouble>> FindAsync(DmsDb db, string scope, DateTime now, int stationsInNetwork)
    {
        var names = (await db.KeyCustomers.AsNoTracking().Select(k => new { k.Station, k.Name }).ToListAsync()).ToLookup(k => k.Station, k => k.Name, StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0 || stationsInNetwork == 0) return [];
        var since = now.AddDays(-Days);
        // An outage of one 0.4 kV feeder may have passed the customer by.
        var rows = db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.StartedAt >= since && o.PlannedOrderId == null && o.Cause != OutageCause.Planned && o.LowFeeder == "");
        var all = (await rows.Select(o => new { o.StartedAt, o.EndedAt, Count = o.Stations.Count }).ToListAsync()).Where(o => (o.EndedAt ?? now) - o.StartedAt > GridEngine.SustainedInterruption).Sum(o => o.Count);
        var usual = (double)all / stationsInNetwork;
        List<(int Id, string Section, string Station, TimeSpan Length)> own = [];
        foreach (var some in names.Select(n => n.Key).Chunk(500))
            own.AddRange((await rows.SelectMany(o => o.Stations, (o, s) => new { o.Id, o.Section, s.Station, s.From, s.To }).Where(x => some.Contains(x.Station)).ToListAsync()).Select(x => (x.Id, x.Section ?? "", x.Station, (x.To ?? now) - x.From)));
        List<KeyTrouble> found = [];
        foreach (var g in own.Where(o => o.Length > GridEngine.SustainedInterruption).GroupBy(o => o.Station, StringComparer.OrdinalIgnoreCase))
        {
            var outages = g.Select(o => o.Id).Distinct().Order().ToList();
            if (outages.Count < Least || Poisson.AtLeast(outages.Count, usual) >= Chance) continue;
            var section = g.Where(o => o.Section != "").DistinctBy(o => o.Id).GroupBy(o => o.Section).MaxBy(s => s.Count());
            var mostly = section is not null && section.Count() >= 2 && section.Count() * 2 >= outages.Count;
            found.Add(new(g.Key, [.. names[g.Key].Distinct()], outages, usual, TimeSpan.FromMinutes(g.Sum(o => o.Length.TotalMinutes)), mostly ? section!.Key : "", mostly ? section!.Count() : 0));
        }
        return [.. found.OrderByDescending(k => k.Outages.Count).ThenByDescending(k => k.Dark)];
    }

    public static string Name(KeyTrouble k) => $"{string.Join(", ", k.Names.Take(3))}{(k.Names.Count > 3 ? "…" : "")} ({k.Station})";

    public static IReadOnlyList<string> Why(KeyTrouble k)
    {
        List<string> why = [L($"Dugih prekida za {Days} dana: {k.Outages.Count}, a stanica u mreži ih u proseku ima {k.Usual:0.0}. Ukupno bez napona: {k.Dark.Text()}.")];
        if (k.Section != "") why.Add(L($"Sa iste deonice, {k.Section}, došlo ih je {k.FromSection}."));
        return why;
    }

    public static string Advice(KeyTrouble k) => k.Section != "" ? L("Prvo sredi tu deonicu. To potrošaču pomaže više nego bilo šta drugo.")
        : L("Prekidi dolaze sa više mesta, pa jedna popravka nije dovoljna. Proveri da li potrošač ima agregat i da li može da dobije drugo napajanje.");

    public static OrderInput Draft(KeyTrouble k) => new()
    {
        Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = k.Section, Title = OutageDesk.Clip(L($"Pregled deonice {k.Section}, važan potrošač ostaje bez struje"), 200),
        Description = OutageDesk.Clip($"{Name(k)}. {string.Join(" ", Why(k))}", 2000),
    };
}
