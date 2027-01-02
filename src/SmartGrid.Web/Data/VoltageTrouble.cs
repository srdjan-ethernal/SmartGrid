using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Samples">Measured at the station in the same weeks, zero when nothing is known.</param>
/// <param name="Below">Of them under 90%.</param>
/// <param name="Above">Of them over 110%.</param>
public sealed record VoltageTrouble(VoltageComplaint Complaint, int Samples, int Below, int Above)
{
    /// <summary>The station itself has been out of the limits.</summary>
    public bool AtStation => Below + Above > 0;
}

/// <summary>Puts the complaints about the voltage next to what was measured, which tells where to look: in the station or behind it.</summary>
public static class VoltageTroubles
{
    public static async Task<IReadOnlyList<VoltageTrouble>> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-VoltageComplaints.Days);
        var rows = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.Kind == CallKind.BadVoltage && c.OutageId == null && c.Station != "" && c.ReceivedAt >= since && c.ReceivedAt <= now)
            .Select(c => new { c.Id, c.MeteringPoint, c.Phone, c.Address, c.Station, c.LowFeeder, c.ReceivedAt, c.OrderId }).ToListAsync();
        var found = VoltageComplaints.Find(rows.Select(c => new VoltageCall(c.Id, ReturningCalls.Who(c.MeteringPoint, c.Phone, c.Address), c.Station, c.LowFeeder, c.ReceivedAt)), now);
        if (found.Count == 0) return [];
        var stations = found.Select(f => f.Station).ToList();
        // Somebody works on it already, at the station or on one of the calls.
        var orders = rows.Where(c => c.OrderId is not null).Select(c => c.OrderId!.Value).Distinct().ToList();
        var active = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled && (stations.Contains(o.Element) || orders.Contains(o.Id))).Select(o => new { o.Id, o.Element }).ToListAsync();
        var (busy, open) = (active.Select(a => a.Element).ToHashSet(StringComparer.OrdinalIgnoreCase), active.Select(a => a.Id).ToHashSet());
        foreach (var c in rows) if (c.OrderId is { } order && open.Contains(order)) busy.Add(c.Station);

        var (key, week) = (MeterReadings.HistoryKey(engine), VoltageQuality.WeekOf(since));
        var samples = await db.VoltageWeeks.AsNoTracking().Where(w => w.Key == key && w.Week >= week).SumAsync(w => w.Samples);
        var outside = (await db.VoltageDeviations.AsNoTracking().Where(d => d.Key == key && d.Week >= week && stations.Contains(d.Station)).Select(d => new { d.Station, d.Below, d.Above }).ToListAsync())
            .GroupBy(d => d.Station).ToDictionary(g => g.Key, g => (Below: g.Sum(d => d.Below), Above: g.Sum(d => d.Above)));
        return [.. from f in found where !busy.Contains(f.Station) let o = outside.GetValueOrDefault(f.Station) select new VoltageTrouble(f, samples, o.Below, o.Above)];
    }

    public static string Title(VoltageTrouble t) => L($"Proveri napon kod {t.Complaint.Station}, žali se više potrošača: {t.Complaint.Customers}");

    public static IReadOnlyList<string> Why(VoltageTrouble t)
    {
        var c = t.Complaint;
        List<string> why = [L($"Prijave za {VoltageComplaints.Days} dana: {string.Join(", ", c.Calls.TakeLast(8).Select(x => x.Id))}.")];
        if (c.LowFeeder != "") why.Add(L($"Svi su na izvodu 0,4 kV {c.LowFeeder}."));
        if (c.Hour is { } hour) why.Add(L($"Većina javlja u isto doba dana, {hour}–{hour + VoltageComplaints.PartHours} h."));
        why.Add(t.Samples == 0 ? L("Za ovu stanicu nema zabeleženih vrednosti napona.")
            : t.AtStation ? L($"Napon na stanici je bio van granica. Od {t.Samples} vrednosti ispod 90%: {t.Below}, iznad 110%: {t.Above}.")
            : L($"Napon na stanici je sve vreme bio u granicama (vrednosti: {t.Samples})."));
        return why;
    }

    public static string Advice(VoltageTrouble t) => t.Samples == 0 ? L("Izmeri napon u stanici i kod jednog od potrošača, da se vidi gde se gubi.")
        : t.Below > 0 && t.Below >= t.Above ? L("Traži u stanici i na srednjem naponu: položaj preklopke, opterećenje transformatora, uklopno stanje.")
        : t.Above > 0 ? L("Napon je previsok već u stanici: proveri položaj preklopke i solarne elektrane u blizini.")
        : L("Stanica je u redu, pa traži iza nje: spojevi, presek i opterećenje izvoda 0,4 kV, prekid nule, raspored po fazama.");

    public static OrderInput Draft(VoltageTrouble t) => new()
    {
        Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = t.Complaint.Station,
        Title = OutageDesk.Clip(L($"Loš napon, više potrošača, {t.Complaint.Station}"), 200),
        Description = OutageDesk.Clip(string.Join(" ", Why(t)) + " " + Advice(t), 2000),
    };
}
