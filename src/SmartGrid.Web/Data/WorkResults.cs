using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>Whether maintenance and new equipment have really brought fewer faults, compared with places where nothing was done.</summary>
public static class WorkResults
{
    public const int Years = 5, MostWorks = 1000;
    /// <summary>Faults that better equipment or a cleared line could have prevented.</summary>
    private static readonly OutageCause[] Preventable = [OutageCause.Unknown, OutageCause.Equipment, OutageCause.Overload, OutageCause.Weather, OutageCause.Vegetation, OutageCause.Animals];

    public static async Task<IReadOnlyList<WorkEffect>> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now, model) = (engine.Scope, engine.Snapshot.Time, engine.Model);
        var since = now.AddYears(-Years);
        var outages = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.StartedAt >= since && o.StartedAt <= now && !o.ForceMajeure && o.PlannedOrderId == null && Preventable.Contains(o.Cause))
            .Select(o => new { o.Origin, o.Section, o.Device, o.StartedAt }).ToListAsync();
        if (outages.Count == 0) return [];
        var begun = outages.Min(o => o.StartedAt);
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Kind == OrderKind.Maintenance && o.Status == OrderStatus.Done && o.Element != "" && o.FinishedAt >= since)
            .OrderByDescending(o => o.FinishedAt).Take(MostWorks).Select(o => new { o.Id, o.Element, o.PlanId, At = o.FinishedAt!.Value }).ToListAsync();
        var plans = await db.MaintenancePlans.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Title);
        var first = DateOnly.FromDateTime(begun);
        var installed = await db.Assets.AsNoTracking().Where(a => a.Scope == scope && a.Element != "" && a.InstalledOn > first && (a.Kind == AssetKind.Cable || a.Kind == AssetKind.OverheadLine || a.Kind == AssetKind.DistributionTransformer))
            .Select(a => new { a.Element, a.InstalledOn }).Take(MostWorks).ToListAsync();

        var sections = model.Branches.Where(b => !b.Coupler).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stations = model.Buses.Where(b => !b.IsSource).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A section is compared with sections and a station with stations.
        IReadOnlyList<WorkEffect> Of(HashSet<string> places, string other, Func<OutageOrigin, string?, string, string?> placeOf)
        {
            var found = outages.Select(o => (Place: placeOf(o.Origin, o.Section, o.Device), o.StartedAt)).Where(x => x.Place is not null && places.Contains(x.Place)).ToLookup(x => x.Place!, x => x.StartedAt, StringComparer.OrdinalIgnoreCase);
            var faults = places.ToDictionary(p => p, p => (IReadOnlyList<DateTime>)[.. found[p]], StringComparer.OrdinalIgnoreCase);
            var works = orders.Where(o => places.Contains(o.Element)).Select(o => new DoneWork(o.Id, o.Element, o.PlanId is { } plan && plans.TryGetValue(plan, out var title) ? title : other, o.At))
                .Concat(installed.Where(a => places.Contains(a.Element)).Select(a => new DoneWork(0, a.Element, L("Ugradnja nove opreme"), a.InstalledOn!.Value.ToDateTime(default))));
            return WorkEffects.Find(works, faults, begun, now);
        }
        return await Task.Run<IReadOnlyList<WorkEffect>>(() =>
        [
            .. Of(sections, L("Ostalo održavanje deonica"), (_, section, _) => section),
            .. Of(stations, L("Ostalo održavanje stanica"), (origin, section, device) => origin == OutageOrigin.Reported && string.IsNullOrEmpty(section) ? device : null),
        ]);
    }

    public static string Text(WorkEffect e) => e.Verdict switch
    {
        EffectVerdict.Fewer => L("Pomaže: kvarova je manje nego na sličnim mestima"), EffectVerdict.More => L("Kvarova je više nego na sličnim mestima, proveri kako se radi"), _ => L("Razlika se još ne vidi"),
    };
}
