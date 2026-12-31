using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>How long the parts in the warehouse will last, from what the orders have really taken.</summary>
public static class StockPlan
{
    public const int DefaultLeadDays = 30, MostLeadDays = 365;

    /// <summary>Days from an order to a supplier until the delivery, as the utility has written it.</summary>
    public static async Task<int> LeadDaysAsync(DmsDb db) =>
        int.TryParse((await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == SettingRow.StockLeadDays))?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : DefaultLeadDays;

    /// <summary>By item; the ones that are spent too seldom are not there.</summary>
    public static async Task<IReadOnlyDictionary<int, StockForecast>> ForecastAsync(DmsDb db, string scope, IReadOnlyList<StockItemRow> items, int lead)
    {
        var (now, since) = (DateTime.UtcNow, DateTime.UtcNow.AddDays(-StockForecast.Window));
        var first = await db.StockMoves.Where(m => m.Scope == scope).GroupBy(m => m.ItemId).Select(g => new { g.Key, At = g.Min(m => m.At) }).ToDictionaryAsync(g => g.Key, g => g.At);
        // What a job has brought back is taken off what it took.
        var used = (await db.StockMoves.AsNoTracking().Where(m => m.Scope == scope && m.OrderId != null && m.At >= since).Select(m => new { m.ItemId, m.OrderId, m.At, m.Quantity }).ToListAsync())
            .GroupBy(m => (m.ItemId, m.OrderId)).Select(g => (g.Key.ItemId, At: g.Min(m => m.At), Quantity: -g.Sum(m => m.Quantity))).ToLookup(u => u.ItemId, u => (u.At, u.Quantity));
        return items.Where(i => first.ContainsKey(i.Id)).Select(i => (i.Id, Forecast: StockForecast.Of(used[i.Id], i.Quantity, first[i.Id], now, lead, i.Unit.Trim().ToLowerInvariant() is not ("m" or "km" or "kg" or "l"))))
            .Where(x => x.Forecast is not null).ToDictionary(x => x.Id, x => x.Forecast!);
    }

    public static string Why(StockItemRow item, StockForecast f) => L($"Za {f.Days} dana utrošeno je na {f.Jobs} naloga, oko {f.PerMonth:0.#} {item.Unit} mesečno.");
    public static string Lasts(StockForecast f, int lead) => f.DaysLeft < 1 ? L($"Na stanju nema ničega, a isporuka traje oko {lead} dana.") : L($"Ovim tempom traje još oko {f.DaysLeft:0} dana, a isporuka traje oko {lead}.");
}
