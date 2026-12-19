using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>A limitation of a plant. Written only by the engine.</summary>
public sealed class CurtailmentRow
{
    public int Id { get; set; }
    public Guid Key { get; set; }
    /// <summary>See <see cref="EngineState.Scope"/>.</summary>
    public string Scope { get; set; } = "";
    public string Plant { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Approved power at that time.</summary>
    public double Kw { get; set; }
    public double Percent { get; set; }
    public bool Disconnected { get; set; }
    public string Reason { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>0 when a person decided.</summary>
    public int PlanId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>While it lasts, the engine knows a newer figure.</summary>
    public double EnergyKwh { get; set; }

    public string Text => Disconnected ? L("Isključena") : L($"Do {Percent:0}% ({Kw * Percent / 100:N0} kW)");
}

/// <summary>Reads limitations of plants. One belongs to every period that it lasted in.</summary>
public sealed class PlantReports(IDbContextFactory<DmsDb> factory)
{
    /// <param name="to">The first day after the period.</param>
    /// <param name="snapshot">For those that still last.</param>
    public async Task<IReadOnlyList<CurtailmentRow>> LimitsAsync(string scope, DateTime from, DateTime to, GridSnapshot snapshot)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Curtailments.AsNoTracking().Where(c => c.Scope == scope && c.StartedAt < to && (c.EndedAt == null || c.EndedAt >= from))
            .OrderByDescending(c => c.StartedAt).ThenByDescending(c => c.Id).ToListAsync();
        var lasting = snapshot.Plants.Where(p => p.Limit is not null).ToDictionary(p => p.Limit!.Id, p => p.Limit!.EnergyKwh);
        foreach (var row in rows) if (row.EndedAt is null && lasting.TryGetValue(row.Key, out var energy)) row.EnergyKwh = energy;
        return rows;
    }

    public static byte[] Export(IReadOnlyList<CurtailmentRow> rows, DateTime from, DateTime to, DateTime now, string network, string mode) => ExcelTables.Export(
        new("Ograničenja", ["Elektrana", "Naziv", "Odobrena snaga (kW)", "Dozvoljeno (%)", "Isključena", "Početak", "Kraj", "Trajanje (h)", "Nepredato (kWh)", "Razlog", "Uneo"],
            rows.Select(r => new object?[] { r.Plant, r.Name, r.Kw, r.Percent, r.Disconnected ? L("Da") : L("Ne"), r.StartedAt, r.EndedAt,
                Math.Round(((r.EndedAt ?? now) - r.StartedAt).TotalHours, 2), Math.Round(r.EnergyKwh, 1), r.Reason, r.User })),
        new("Podaci", ["Podatak", "Vrednost"],
            [[L("Mreža"), network], [L("Režim rada"), mode], [L("Od dana"), from.ToString(DayFormat)], [L("Do dana"), to.AddDays(-1).ToString(DayFormat)],
             [L("Izračunato"), now.ToString(DayTimeFormat)],
             [L("Pravilo"), L("Nepredata energija je procena: razlika onoga što bi elektrana mogla da da po proračunu sunca i onoga što je davala. Pri radu sa opremom sistem ne zna koliko je oblačno, pa je po oblačnom danu precenjena. Nije obračunska vrednost.")]]));
}
