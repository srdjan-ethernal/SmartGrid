using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>Customers whose report was closed and came back, and nobody is working on it.</summary>
public static class CallReturns
{
    /// <param name="station">Only of this one, when a new call has just been written down.</param>
    public static async Task<IReadOnlyList<ReturningCall>> FindAsync(DmsDb db, string scope, DateTime now, string? station = null)
    {
        var since = now.AddDays(-ReturningCalls.Days);
        // A call that belongs to a known outage has its explanation.
        var rows = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ReceivedAt >= since && c.OutageId == null && (c.Kind == CallKind.NoSupply || c.Kind == CallKind.BadVoltage) && (station == null || c.Station == station))
            .Select(c => new { c.Id, c.MeteringPoint, c.Phone, c.Address, c.Kind, c.Station, c.ReceivedAt, c.ClosedAt, c.Resolution, c.OrderId }).ToListAsync();
        var found = ReturningCalls.Find(rows.Select(c => new KnownCall(c.Id, ReturningCalls.Who(c.MeteringPoint, c.Phone, c.Address), c.Kind.ToString(), c.Station, c.ReceivedAt, c.ClosedAt, c.Resolution)), now);
        if (found.Count == 0) return found;
        var orders = rows.Where(c => c.OrderId is not null).ToDictionary(c => c.Id, c => c.OrderId!.Value);
        var ids = orders.Values.Distinct().ToList();
        var working = (await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id) && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => o.Id).ToListAsync()).ToHashSet();
        // An inspection of the whole station may have been opened without any of the calls.
        var stations = found.Select(r => r.Station).Distinct().ToList();
        var inspected = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Kind == OrderKind.Inspection && stations.Contains(o.Element) && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => o.Element).ToListAsync()).ToHashSet();
        return [.. found.Where(r => !inspected.Contains(r.Station) && !r.Calls.Any(c => orders.TryGetValue(c.Id, out var order) && working.Contains(order)))];
    }

    private static string What(ReturningCall r) => r.Kind == nameof(CallKind.BadVoltage) ? L("loš napon") : L("nema struje");

    public static string Title(ReturningCall r) => L($"Nađi pravi uzrok kod {r.Station}: isti potrošač je {r.Calls.Count} puta javio isto ({What(r)})");

    public static IReadOnlyList<string> Why(ReturningCall r)
    {
        List<string> why = [L($"Prijave: {string.Join(", ", r.Calls.Select(c => $"{c.Id} ({ShowDay(c.At)})"))}.")];
        if (r.Solved.Count > 0) why.Add(L($"Zatvarane su ovako: {string.Join("; ", r.Solved.Take(4).Select(s => "„" + OutageDesk.Clip(s, 120) + "“"))}."));
        why.Add(L($"Posle zatvaranja se vratila {r.Returns} puta, a u to vreme nije bilo poznatog prekida."));
        return why;
    }

    public static OrderInput Draft(ReturningCall r) => new()
    {
        Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = r.Station, CallId = r.Calls[^1].Closed is null ? r.Calls[^1].Id : null,
        Title = OutageDesk.Clip(L($"Prijava koja se vraća: {What(r)}, {r.Station}"), 200),
        Description = OutageDesk.Clip(string.Join(" ", Why(r)) + " " + L("Proveri ceo put do potrošača: priključak, izvod 0,4 kV i spojeve u stanici."), 2000),
    };
}
