using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum StockKind { Cable, Joint, Termination, Fuse, Insulator, Conductor, Transformer, Other }

/// <summary>A spare part kept for repairs, in one warehouse.</summary>
public sealed class StockItemRow
{
    public int Id { get; set; }
    /// <summary>The name crews write on an order; a material of an order with this name comes from here.</summary>
    public string Name { get; set; } = "";
    public string Unit { get; set; } = "kom";
    public StockKind Kind { get; set; }
    public string Warehouse { get; set; } = "";
    /// <summary>On hand. Only real work changes it; a simulation does not.</summary>
    public double Quantity { get; set; }
    /// <summary>Below this the item is to be ordered.</summary>
    public double Minimum { get; set; }
    /// <summary>Usually spent on one fault of a cable, for the readiness before a storm.</summary>
    public double PerCableFault { get; set; }
    /// <summary>Usually spent on one fault of an overhead line.</summary>
    public double PerOverheadFault { get; set; }
}

/// <summary>What came in or went out. Rows are only ever added.</summary>
public sealed class StockMoveRow
{
    public long Id { get; set; }
    public int ItemId { get; set; }
    public string Scope { get; set; } = "";
    /// <summary>Positive for what came in, negative for what went out.</summary>
    public double Quantity { get; set; }
    public int? OrderId { get; set; }
    public string Note { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>UTC.</summary>
    public DateTime At { get; set; }
}

/// <param name="Need">For the faults to prepare for.</param>
public sealed record StockNeed(StockItemRow Item, double Need, double OnHand)
{
    public double Missing => Math.Max(0, Need - OnHand);
}

/// <param name="Faults">To prepare for: the expected ones and a margin, about what will not be exceeded in nineteen cases of twenty.</param>
/// <param name="Crews">Busy at once at the worst time, by the forecast.</param>
/// <param name="ActiveCrews">Crews on the list.</param>
public sealed record StockReadiness(double CableFaults, double OverheadFaults, int Faults, int Crews, int ActiveCrews, IReadOnlyList<StockNeed> Items)
{
    public bool Short => Crews > ActiveCrews || Items.Any(i => i.Missing > 0);
}

public sealed record StockView(IReadOnlyList<StockItemRow> Items, IReadOnlyList<(StockMoveRow Move, string Item)> Moves, IReadOnlyDictionary<int, double> Simulated)
{
    /// <summary>By item, only for those that are spent often enough.</summary>
    public IReadOnlyDictionary<int, StockForecast> Forecasts { get; init; } = new Dictionary<int, StockForecast>();
    public int LeadDays { get; init; } = StockPlan.DefaultLeadDays;
}

public static class StockBook
{
    public const int ShownMoves = 50;

    /// <summary>The usual spare parts of a 10 kV network, with what one fault takes, to start a list from.</summary>
    public static IReadOnlyList<StockItemRow> Usual() =>
    [
        new() { Name = L("Kabl XHE 49-A 3x(1x150 mm²)"), Unit = "m", Kind = StockKind.Cable, Minimum = 300, PerCableFault = 30 },
        new() { Name = L("Kablovska spojnica 10 kV"), Unit = L("kom"), Kind = StockKind.Joint, Minimum = 10, PerCableFault = 2 },
        new() { Name = L("Kablovska završnica 10 kV"), Unit = L("kom"), Kind = StockKind.Termination, Minimum = 6, PerCableFault = 0.3 },
        new() { Name = L("Visokonaponski osigurač 10 kV"), Unit = L("kom"), Kind = StockKind.Fuse, Minimum = 30, PerCableFault = 0.5, PerOverheadFault = 1.5 },
        new() { Name = L("Potporni izolator 10 kV"), Unit = L("kom"), Kind = StockKind.Insulator, Minimum = 30, PerOverheadFault = 3 },
        new() { Name = L("Uže Al/Č 50/8 mm²"), Unit = "m", Kind = StockKind.Conductor, Minimum = 500, PerOverheadFault = 60 },
        new() { Name = L("Transformator 10/0,4 kV 630 kVA"), Unit = L("kom"), Kind = StockKind.Transformer, Minimum = 1, PerCableFault = 0.02, PerOverheadFault = 0.03 },
    ];

    /// <summary>The faults to prepare for: the expected number and twice its square root, as for rare events that come independently.</summary>
    public static int Prepare(double expected) => expected <= 0 ? 0 : (int)Math.Ceiling(expected + 2 * Math.Sqrt(expected));

    public static StockReadiness Ready(RiskResult risk, IReadOnlyList<StockItemRow> items, int activeCrews)
    {
        var faults = Prepare(risk.ExpectedFaults);
        var share = risk.ExpectedFaults > 0 ? risk.OverheadFaults / risk.ExpectedFaults : 0;
        var (overhead, cable) = (faults * share, faults * (1 - share));
        var needs = items.Where(i => i.PerCableFault > 0 || i.PerOverheadFault > 0).GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            // Rounded, not up: a part that one fault in fifty takes is not prepared for one fault.
            .Select(g => new StockNeed(g.First(), Math.Round(cable * g.First().PerCableFault + overhead * g.First().PerOverheadFault, MidpointRounding.AwayFromZero), g.Sum(i => i.Quantity)))
            .Where(r => r.Need > 0).OrderByDescending(r => r.Missing).ThenBy(r => r.Item.Name).ToList();
        return new(risk.CableFaults, risk.OverheadFaults, faults, risk.MostCrews, activeCrews, needs);
    }

    /// <summary>The item a material written on an order comes from: the same name, in the warehouse with most of it.</summary>
    public static async Task<StockItemRow?> FindAsync(DmsDb db, string name)
    {
        var key = name.Trim().ToLower();
        var items = await db.StockItems.Where(i => i.Name.ToLower() == key).ToListAsync();
        return items.MaxBy(i => i.Quantity);
    }

    /// <summary>Records a move; in real work it also changes what is on hand.</summary>
    public static void Move(DmsDb db, StockItemRow item, string scope, double quantity, int? order, string note, string user)
    {
        db.StockMoves.Add(new() { ItemId = item.Id, Scope = scope, Quantity = quantity, OrderId = order, Note = note, User = user, At = DateTime.UtcNow });
        if (scope == "live") item.Quantity += quantity;
    }

    /// <summary>"1 kvar", "3 kvara", "12 kvarova".</summary>
    public static string Faults(int n) => n % 10 == 1 && n % 100 != 11 ? L($"{n} kvar") : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? L($"{n} kvara") : L($"{n} kvarova");

    public static string? Check(StockItemRow item) =>
        string.IsNullOrWhiteSpace(item.Name) ? L("upiši naziv")
        : item.Name.Length > 150 ? L("naziv je predugačak")
        : string.IsNullOrWhiteSpace(item.Unit) || item.Unit.Length > 20 ? L("upiši jedinicu, do 20 znakova")
        : item.Warehouse.Length > 100 ? L("naziv skladišta je predugačak")
        : !double.IsFinite(item.Quantity) || item.Quantity < 0 ? L("stanje ne može biti manje od nule")
        : !double.IsFinite(item.Minimum) || item.Minimum < 0 ? L("minimum ne može biti manji od nule")
        : item.PerCableFault is < 0 or > 10_000 || item.PerOverheadFault is < 0 or > 10_000 ? L("potrošnja po kvaru mora biti od 0 do 10.000")
        : null;
}

public static class StockTexts
{
    public static string Text(this StockKind kind) => kind switch
    {
        StockKind.Cable => L("Kabl"),
        StockKind.Joint => L("Spojnica"),
        StockKind.Termination => L("Završnica"),
        StockKind.Fuse => L("Osigurač"),
        StockKind.Insulator => L("Izolator"),
        StockKind.Conductor => L("Uže"),
        StockKind.Transformer => L("Transformator"),
        _ => L("Ostalo"),
    };
}

/// <summary>For pages.</summary>
public sealed class StockDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<StockView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var items = await db.StockItems.AsNoTracking().OrderBy(i => i.Kind).ThenBy(i => i.Name).ThenBy(i => i.Warehouse).ToListAsync();
        var names = items.ToDictionary(i => i.Id, i => i.Name);
        var moves = await db.StockMoves.AsNoTracking().Where(m => m.Scope == engine.Scope).OrderByDescending(m => m.Id).Take(StockBook.ShownMoves).ToListAsync();
        // In a simulation what was spent is shown beside the stock, which it does not change.
        var simulated = engine.Scope == "live" ? new Dictionary<int, double>()
            : await db.StockMoves.Where(m => m.Scope == engine.Scope).GroupBy(m => m.ItemId).Select(g => new { g.Key, Sum = g.Sum(m => m.Quantity) }).ToDictionaryAsync(g => g.Key, g => g.Sum);
        var lead = await StockPlan.LeadDaysAsync(db);
        return new(items, [.. moves.Select(m => (m, names.GetValueOrDefault(m.ItemId, "?")))], simulated) { LeadDays = lead, Forecasts = await StockPlan.ForecastAsync(db, engine.Scope, items, lead) };
    }

    /// <summary>Takes the proposed quantity as the minimum, so that the item is on the list of what to order in time.</summary>
    public async Task<CommandResult> TakeLevelAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Magacin vodi dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.StockItems.FindAsync(id) is not { } item) return new(false, L("Stavka više ne postoji."));
        if (!(await StockPlan.ForecastAsync(db, engine.Scope, [item], await StockPlan.LeadDaysAsync(db))).TryGetValue(id, out var forecast)) return new(false, L("Za ovu stavku još nema dovoljno utroška da bi se minimum predložio."));
        var before = item.Minimum;
        item.Minimum = forecast.Level;
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Magacin: minimum za {item.Name} promenjen sa {before:0.###} na {item.Minimum:0.###} {item.Unit}, po utrošku"));
        return new(true, L("Minimum je promenjen."));
    }

    public async Task<CommandResult> SetLeadDaysAsync(int days)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Magacin vodi dispečer ili administrator."));
        if (days is < 1 or > StockPlan.MostLeadDays) return new(false, L("Isporuka može da traje od 1 do 365 dana."));
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Settings.FindAsync(SettingRow.StockLeadDays) ?? db.Settings.Add(new() { Key = SettingRow.StockLeadDays }).Entity;
        row.Value = days.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Magacin: isporuka rezervnih delova traje {days} dana"));
        return new(true, L("Trajanje isporuke je sačuvano."));
    }

    public async Task<IReadOnlyList<string>> NamesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.StockItems.Select(i => i.Name).Distinct().OrderBy(n => n).ToListAsync();
    }

    public async Task<CommandResult> SaveAsync(StockItemRow item)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Magacin vodi dispečer ili administrator."));
        item.Name = item.Name.Trim();
        item.Warehouse = item.Warehouse.Trim();
        item.Unit = item.Unit.Trim();
        if (StockBook.Check(item) is { } wrong) return new(false, L($"Stavka: {wrong}."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.StockItems.AnyAsync(i => i.Id != item.Id && i.Name.ToLower() == item.Name.ToLower() && i.Warehouse.ToLower() == item.Warehouse.ToLower()))
            return new(false, L("Ta stavka već postoji u tom skladištu."));
        if (item.Id == 0)
        {
            db.StockItems.Add(item);
            await db.SaveChangesAsync();
            if (item.Quantity > 0) { db.StockMoves.Add(new() { ItemId = item.Id, Scope = "live", Quantity = item.Quantity, Note = "početno stanje", User = user.UserName!, At = DateTime.UtcNow }); await db.SaveChangesAsync(); }
            var inWarehouse = item.Warehouse == "" ? "" : $" ({item.Warehouse})";
            host.Audit(user.UserName!, L($"Magacin: nova stavka {item.Name}{inWarehouse}, {item.Quantity:0.###} {item.Unit}"));
            return new(true, L("Stavka je dodata."));
        }
        if (await db.StockItems.FindAsync(item.Id) is not { } row) return new(false, L("Stavka više ne postoji."));
        var counted = item.Quantity - row.Quantity;
        (row.Name, row.Unit, row.Kind, row.Warehouse, row.Minimum, row.PerCableFault, row.PerOverheadFault) =
            (item.Name, item.Unit, item.Kind, item.Warehouse, item.Minimum, item.PerCableFault, item.PerOverheadFault);
        if (Math.Abs(counted) > 1e-9) StockBook.Move(db, row, "live", counted, null, "popis", user.UserName!);
        await db.SaveChangesAsync();
        var recount = Math.Abs(counted) > 1e-9 ? L($", stanje po popisu {row.Quantity:0.###} {row.Unit}") : "";
        host.Audit(user.UserName!, L($"Magacin: izmenjena stavka {row.Name}{recount}"));
        return new(true, L("Stavka je sačuvana."));
    }

    public async Task<CommandResult> ReceiveAsync(int id, double quantity, string note)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Prijem upisuje dispečer ili administrator."));
        if (!(quantity > 0) || !double.IsFinite(quantity)) return new(false, L("Količina mora da bude veća od nule."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.StockItems.FindAsync(id) is not { } item) return new(false, L("Stavka više ne postoji."));
        StockBook.Move(db, item, engine.Scope, quantity, null, OutageDesk.Clip(note.Trim(), 200) is { Length: > 0 } n ? n : "prijem", user.UserName!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Magacin: primljeno {quantity:0.###} {item.Unit} {item.Name}"));
        return new(true, engine.Scope == "live" ? L("Prijem je upisan.") : L("Prijem je upisan u simulaciji; stvarno stanje se ne menja."));
    }

    public async Task<CommandResult> DeleteAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Stavke briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.StockItems.FindAsync(id) is not { } item) return new(false, L("Stavka više ne postoji."));
        if (await db.StockMoves.AnyAsync(m => m.ItemId == id && m.OrderId != null)) return new(false, L("Stavka je trošena na nalozima; postavi stanje na nulu umesto brisanja."));
        await db.StockMoves.Where(m => m.ItemId == id).ExecuteDeleteAsync();
        db.StockItems.Remove(item);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Magacin: obrisana stavka {item.Name}"));
        return new(true, L("Stavka je obrisana."));
    }

    /// <summary>Adds the usual spare parts that are not on the list yet, with nothing on hand.</summary>
    public async Task<CommandResult> AddUsualAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Magacin vodi dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var names = (await db.StockItems.Select(i => i.Name).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = StockBook.Usual().Where(i => !names.Contains(i.Name)).ToList();
        db.StockItems.AddRange(added);
        await db.SaveChangesAsync();
        if (added.Count > 0) host.Audit(user.UserName!, L($"Magacin: dodato {added.Count} uobičajenih stavki"));
        return new(true, added.Count == 0 ? L("Sve uobičajene stavke su već na spisku.") : L($"Dodato je {added.Count} uobičajenih stavki, sa stanjem nula: upiši stanje po popisu."));
    }
}
