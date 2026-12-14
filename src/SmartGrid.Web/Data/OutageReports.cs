using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <param name="Count">Outages with at least one interruption longer than three minutes.</param>
public sealed record OutageGroup(string Name, int Count, Reliability Figures);

/// <param name="To">The first day after the period.</param>
public sealed record OutageReport(DateTime From, DateTime To, DateTime Now, IReadOnlyList<OutageRow> Outages, Reliability Total,
    IReadOnlyList<OutageGroup> ByKind, IReadOnlyList<OutageGroup> ByCause, IReadOnlyList<OutageGroup> ByFeeder);

/// <summary>Reads outages and computes reliability. An outage belongs to the period in which it began.</summary>
public sealed class OutageReports(IDbContextFactory<DmsDb> factory)
{
    public async Task<IReadOnlyList<OutageRow>> RunningAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db, scope).Where(o => o.EndedAt == null).ToListAsync();
    }

    public async Task<int> CountRunningAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Outages.CountAsync(o => o.Scope == scope && o.EndedAt == null);
    }

    public async Task<OutageRow?> FindAsync(string scope, int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db, scope).FirstOrDefaultAsync(o => o.Id == id);
    }

    public async Task<OutageReport> ComputeAsync(string scope, int totalCustomers, DateTime from, DateTime to, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        var outages = await Query(db, scope).Where(o => o.StartedAt >= from && o.StartedAt < to).ToListAsync();
        Reliability Figures(IEnumerable<OutageRow> rows)
        {
            var list = rows.ToList();
            return OutageStatistics.Compute(list.SelectMany(o => o.Interruptions()), totalCustomers, now, list.Sum(o => o.EnergyKwh));
        }
        IReadOnlyList<OutageGroup> Group(Func<OutageRow, string> key) => [.. outages.GroupBy(key)
            .Select(g => new OutageGroup(g.Key, g.Count(o => IsSustained(o, now)), Figures(g)))
            .OrderByDescending(g => g.Figures.CustomerMinutes).ThenByDescending(g => g.Count)];
        return new(from, to, now, outages, Figures(outages), Group(Kind), Group(o => o.Cause.Text()),
            Group(o => o.Feeder == "" ? "Bez izvoda" : "Izvod " + o.Feeder));
    }

    public static string Kind(OutageRow o) => o.Cause == OutageCause.Planned ? "Planirani" : o.ForceMajeure ? "Neplanirani, viša sila" : "Neplanirani";

    public static bool IsSustained(OutageRow o, DateTime now) =>
        o.Stations.Any(s => (s.To ?? now) - s.From > GridEngine.SustainedInterruption);

    /// <summary>For the report to the regulator, and for anybody who wants to check the figures.</summary>
    public static byte[] Export(OutageReport report, string network, string mode) => ExcelTables.Export(
        new("Pokazatelji", ["Grupa", "Dugih prekida", "SAIDI (min)", "SAIFI", "CAIDI (min)", "MAIFI", "Neisporučeno (kWh)"],
            [Row("Ukupno", report.Outages.Count(o => IsSustained(o, report.Now)), report.Total),
             .. Rows("Vrsta", report.ByKind), .. Rows("Uzrok", report.ByCause), .. Rows("Izvod", report.ByFeeder)]),
        new("Prekidi", ["Broj", "Početak", "Kraj", "Trajanje (min)", "Vrsta", "Nastanak", "Uzrok", "Izvod", "Aparat", "Deonica u kvaru", "Stanica", "Potrošača", "SAIDI (min)", "SAIFI", "Neisporučeno (kWh)", "Napomena"],
            report.Outages.Select(o =>
            {
                var f = o.Figures(report.Total.TotalCustomers, report.Now);
                return new object?[] { o.Id, o.StartedAt, o.EndedAt, Math.Round(o.Duration(report.Now).TotalMinutes, 1), Kind(o), o.Origin.Text(), o.Cause.Text(), o.Feeder, o.Device,
                    o.Section, o.Stations.Select(s => s.Station).Distinct().Count(), o.Customers, Math.Round(f.Saidi, 3), Math.Round(f.Saifi, 4), Math.Round(o.EnergyKwh, 1), o.Note };
            })),
        new("Stanice", ["Prekid", "Stanica", "Naziv", "Potrošača", "Od", "Do", "Trajanje (min)"],
            report.Outages.SelectMany(o => o.Stations.OrderBy(s => s.Position).Select(s =>
                new object?[] { o.Id, s.Station, s.Name, s.Customers, s.From, s.To, Math.Round(((s.To ?? report.Now) - s.From).TotalMinutes, 1) }))),
        new("Podaci", ["Podatak", "Vrednost"],
            [["Mreža", network], ["Režim rada", mode], ["Od dana", report.From.ToString("dd.MM.yyyy.")], ["Do dana", report.To.AddDays(-1).ToString("dd.MM.yyyy.")],
             ["Izračunato", report.Now.ToString("dd.MM.yyyy. HH:mm")], ["Ukupno potrošača", report.Total.TotalCustomers],
             ["Pravilo", "Prekidi do 3 minuta su kratki i ulaze samo u MAIFI. Prekid pripada periodu u kome je počeo. Prekidi u toku računaju se do trenutka izveštaja."]]));

    private static IEnumerable<object?[]> Rows(string kind, IReadOnlyList<OutageGroup> groups) =>
        groups.Select(g => Row($"{kind}: {g.Name}", g.Count, g.Figures));

    private static object?[] Row(string name, int count, Reliability r) =>
        [name, count, Math.Round(r.Saidi, 3), Math.Round(r.Saifi, 4), Math.Round(r.Caidi, 1), Math.Round(r.Maifi, 4), Math.Round(r.EnergyNotSuppliedKwh, 1)];

    private static IQueryable<OutageRow> Query(DmsDb db, string scope) =>
        db.Outages.AsNoTracking().Include(o => o.Stations).Where(o => o.Scope == scope).OrderByDescending(o => o.StartedAt).ThenByDescending(o => o.Id);
}
