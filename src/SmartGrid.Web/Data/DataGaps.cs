using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <param name="Uses">What would be better with it.</param>
public sealed record DataGap(string Text, int Missing, int Total, IReadOnlyList<string> Uses, string Link)
{
    public double Share => (double)Missing / Total;
    /// <summary>What is missing often and is used in many places comes first.</summary>
    public double Weight => Share * Uses.Count;
}

/// <summary>Every proposal is only as good as what people have written down. Counts what is missing, and says what it is needed for.</summary>
public static class DataGaps
{
    public const int Days = 365, Least = 5;

    public static async Task<IReadOnlyList<DataGap>> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now, model) = (engine.Scope, engine.Snapshot.Time, engine.Model);
        var since = now.AddDays(-Days);
        List<DataGap> all = [];
        void Add(string text, int missing, int total, string link, params string[] uses) { if (missing > 0 && total >= Least) all.Add(new(text, missing, total, uses, link)); }

        var faults = db.Outages.Where(o => o.Scope == scope && o.StartedAt >= since && o.StartedAt <= now && o.EndedAt != null && o.PlannedOrderId == null);
        Add(L("Uzrok završenog prekida"), await faults.CountAsync(o => o.Cause == OutageCause.Unknown), await faults.CountAsync(), "/prekidi",
            L("Šta je zajedničko kvarovima"), L("Da li održavanje pomaže"), L("Zašto je SAIDI drugačiji"), L("Kratki prekidi koji najavljuju kvar"));
        var done = db.Orders.Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= since);
        var finished = await done.CountAsync();
        Add(L("Šta je urađeno, u završenom nalogu"), await done.CountAsync(o => o.Result == ""), finished, "/nalozi", L("Slični kvarovi"), L("Šta treba znati o mestu"), L("Obećano u belešci"), L("Uzrok prekida iz beleške ekipe"));
        Add(L("Mesto rada u završenom nalogu"), await done.CountAsync(o => o.Element == ""), finished, "/nalozi", L("Da li održavanje pomaže"), L("Šta treba znati o mestu"), L("Kvarovi koji se ponavljaju"));
        Add(L("Kada je rad počeo, u završenom nalogu"), await done.CountAsync(o => o.StartedAt == null), finished, "/nalozi", L("Plan dana za ekipe"), L("Šta neće stići na vreme"), L("Gde odlazi vreme prekida"));

        var assets = await db.Assets.AsNoTracking().Where(a => a.Scope == scope && a.Status == AssetStatus.InService).Select(a => new { a.Id, a.Element, a.InstalledOn, a.YearMade, a.Type, a.Manufacturer }).ToListAsync();
        var rated = (await (from r in db.AssetRecords join a in db.Assets on r.AssetId equals a.Id where a.Scope == scope && r.Rating != null && r.WithdrawnBy == "" select r.AssetId).Distinct().ToListAsync()).ToHashSet();
        Add(L("Godina proizvodnje ili ugradnje opreme"), assets.Count(a => a.InstalledOn is null && a.YearMade is null), assets.Count, "/oprema", L("Šta je zajedničko kvarovima"), L("Rizik od kvara"), L("Plan ulaganja"));
        Add(L("Tip i proizvođač opreme"), assets.Count(a => a.Type == "" && a.Manufacturer == ""), assets.Count, "/oprema", L("Šta je zajedničko kvarovima"), L("Šta poneti na teren"));
        Add(L("Ocena stanja opreme sa pregleda"), assets.Count(a => !rated.Contains(a.Id)), assets.Count, "/oprema", L("Rizik od kvara"), L("Plan ulaganja"));
        var known = assets.Select(a => a.Element).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sections = model.Branches.Where(b => !b.Coupler).ToList();
        Add(L("Oprema za deonicu, kabl ili vod"), sections.Count(b => !known.Contains(b.Id)), sections.Count, "/oprema", L("Šta je zajedničko kvarovima"), L("Rizik od kvara"), L("Da li održavanje pomaže"));

        var areas = (await db.StationAreas.Select(a => a.Station).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stations = model.Buses.Where(b => b.Customers > 0).ToList();
        Add(L("Ulice koje stanica napaja"), stations.Count(b => !areas.Contains(b.Id)), stations.Count, "/veze", L("Prijava kvara po adresi"), L("Najava planiranih isključenja"));
        return [.. all.OrderByDescending(g => g.Weight).ThenByDescending(g => g.Missing)];
    }
}
