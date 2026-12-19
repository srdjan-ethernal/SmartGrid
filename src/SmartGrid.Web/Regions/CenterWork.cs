using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Regions;

public sealed record CenterOutage(RegionView Region, CenterOutageRow Outage);

/// <param name="Count">Outages with at least one interruption longer than three minutes.</param>
public sealed record RegionReliability(RegionView Region, int Count, Reliability Figures);

/// <param name="To">The first day after the period.</param>
public sealed record CenterReliability(DateTime From, DateTime To, IReadOnlyList<RegionReliability> Regions, RegionReliability? Total, IReadOnlyList<CenterOutage> Outages);

/// <param name="Late">Its planned end has passed in the region's time.</param>
public sealed record CenterOrder(RegionView Region, CenterOrderRow Order, bool Late);

/// <summary>
/// Outages and orders of all regions, from the copies they send. Each region counts with its own customers and its
/// own time, which is not the real one in a simulation. Only what belongs to the mode a region works in now is shown.
/// </summary>
public sealed class CenterWork(CenterDesk desk, IDbContextFactory<DmsDb> factory)
{
    public async Task<IReadOnlyList<CenterOutage>> RunningAsync()
    {
        var regions = await RegionsAsync();
        if (regions.Count == 0) return [];
        var codes = regions.Keys.ToList();
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.CenterOutages.AsNoTracking().Where(o => codes.Contains(o.Region) && o.EndedAt == null).ToListAsync();
        return [.. rows.Where(o => Current(regions[o.Region], o.Scope)).Select(o => new CenterOutage(regions[o.Region], o))
            .OrderByDescending(o => o.Outage.CustomersOut).ThenBy(o => o.Outage.StartedAt)];
    }

    public async Task<CenterReliability> ReliabilityAsync(DateOnly from, DateOnly until)
    {
        var (start, end) = (from.ToDateTime(default), until.AddDays(1).ToDateTime(default));
        var regions = await RegionsAsync();
        if (regions.Count == 0) return new(start, end, [], null, []);
        var codes = regions.Keys.ToList();
        await using var db = await factory.CreateDbContextAsync();
        var rows = (await db.CenterOutages.AsNoTracking().Where(o => codes.Contains(o.Region) && o.StartedAt < end && (o.StartedAt >= start || o.EndedAt == null || o.EndedAt >= start)).ToListAsync())
            .Where(o => Current(regions[o.Region], o.Scope)).ToList();
        var result = new List<RegionReliability>();
        foreach (var region in regions.Values.OrderBy(r => r.Name))
        {
            var status = region.Status!;
            // Earlier outages only show which customers were already without supply.
            var known = rows.Where(o => o.Region == region.Code).SelectMany(o => Interruptions(o).Select(i => (Outage: o, Interruption: i))).ToList();
            var mine = rows.Where(o => o.Region == region.Code && o.StartedAt >= start).ToList();
            var shares = OutageStatistics.Shares([.. known.Select(x => x.Interruption)], status.Time).Zip(known).Where(x => x.Second.Outage.StartedAt >= start).Select(x => x.First);
            var figures = OutageStatistics.Sum(shares, status.Customers, mine.Sum(o => o.EnergyKwh));
            result.Add(new(region, mine.Count(o => IsSustained(o, status.Time)), figures));
        }
        var total = new Reliability(result.Sum(r => r.Figures.TotalCustomers), result.Sum(r => r.Figures.CustomerMinutes), result.Sum(r => r.Figures.SustainedInterruptions),
            result.Sum(r => r.Figures.MomentaryInterruptions), result.Sum(r => r.Figures.EnergyNotSuppliedKwh));
        var all = new RegionView("", L("Cela distribucija"), "", true, null, true, null);
        return new(start, end, result, new(all, result.Sum(r => r.Count), total),
            [.. rows.Where(o => o.StartedAt >= start).OrderByDescending(o => o.StartedAt).Select(o => new CenterOutage(regions[o.Region], o))]);
    }

    public async Task<IReadOnlyList<CenterOrder>> OrdersAsync()
    {
        var regions = await RegionsAsync();
        if (regions.Count == 0) return [];
        var codes = regions.Keys.ToList();
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.CenterOrders.AsNoTracking()
            .Where(o => codes.Contains(o.Region) && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled
                // Nobody will close the orders of a database that the region no longer works with.
                && db.Regions.Any(r => r.Code == o.Region && r.Instance == o.Instance)).ToListAsync();
        return [.. rows.Where(o => Current(regions[o.Region], o.Scope))
            .Select(o => new CenterOrder(regions[o.Region], o, o.PlannedTo < regions[o.Region].Status!.Time))
            .OrderByDescending(o => o.Order.Priority).ThenByDescending(o => o.Late).ThenBy(o => o.Order.PlannedTo ?? DateTime.MaxValue)];
    }

    public static IEnumerable<Interruption> Interruptions(CenterOutageRow o) =>
        (JsonSerializer.Deserialize<List<SharedInterruption>>(o.StationsJson) ?? []).Select(s => new Interruption(s.Station, "", s.Customers, s.From, s.To, o.Origin == OutageOrigin.Reported));

    public static bool IsSustained(CenterOutageRow o, DateTime now) =>
        Interruptions(o).Any(s => (s.To ?? now) - s.From > GridEngine.SustainedInterruption);

    public static string Kind(CenterOutageRow o) => o.Cause == OutageCause.Planned ? L("Planirani") : o.ForceMajeure ? L("Neplanirani, viša sila") : L("Neplanirani");

    public static byte[] Export(CenterReliability report) => ExcelTables.Export(
        new("Pokazatelji", ["Oblast", "Dugih prekida", "Potrošača", "SAIDI (min)", "SAIFI", "CAIDI (min)", "MAIFI", "Neisporučeno (kWh)"],
            [.. report.Regions.Select(Row), .. report.Total is { } total ? [Row(total)] : Array.Empty<object?[]>()]),
        new("Prekidi", ["Oblast", "Broj u oblasti", "Početak", "Kraj", "Trajanje (min)", "Vrsta", "Nastanak", "Uzrok", "Izvod", "Aparat", "Deonica u kvaru", "Potrošača", "Neisporučeno (kWh)"],
            report.Outages.Select(x =>
            {
                var (o, now) = (x.Outage, x.Region.Status!.Time);
                return new object?[] { x.Region.Name, o.SourceId, o.StartedAt, o.EndedAt, Math.Round(((o.EndedAt ?? now) - o.StartedAt).TotalMinutes, 1), Kind(o),
                    o.Origin.Text(), o.Cause.Text(), o.Feeder, o.Device, o.Section, o.Customers, Math.Round(o.EnergyKwh, 1) };
            })),
        new("Podaci", ["Podatak", "Vrednost"],
            [[L("Od dana"), report.From.ToString(DayFormat)], [L("Do dana"), report.To.AddDays(-1).ToString(DayFormat)],
             [L("Izračunato"), DateTime.Now.ToString(DayTimeFormat)],
             [L("Pravilo"), L("Svaka oblast računa sa svojim brojem potrošača i svojim vremenom. Prekidi do 3 minuta su kratki i ulaze samo u MAIFI. Prekid pripada periodu u kome je počeo. Prekidi u toku računaju se do poslednjeg javljanja oblasti.")],
             [L("Režimi"), string.Join("; ", report.Regions.Select(r => $"{r.Region.Name}: {ScadaAdministration.Name(r.Region.Status!.Mode)}"))]]));

    private static object?[] Row(RegionReliability r) =>
        [r.Region.Name, r.Count, r.Figures.TotalCustomers, Math.Round(r.Figures.Saidi, 3), Math.Round(r.Figures.Saifi, 4), Math.Round(r.Figures.Caidi, 1),
         Math.Round(r.Figures.Maifi, 4), Math.Round(r.Figures.EnergyNotSuppliedKwh, 1)];

    /// <summary>Regions this user may see that have ever reported.</summary>
    private async Task<IReadOnlyDictionary<string, RegionView>> RegionsAsync() =>
        (await desk.RegionsAsync()).Where(r => r is { Active: true, Status: not null }).ToDictionary(r => r.Code);

    /// <summary>Older servers do not say which mode they work in. Then everything they sent is shown.</summary>
    private static bool Current(RegionView region, string scope) => region.Status!.Scope is "" || region.Status.Scope == scope;
}
