using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>One item of the checklist of an inspection, as the crew answered it.</summary>
public sealed class InspectionAnswerRow
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    /// <summary>Place in the checklist, from 0.</summary>
    public int Position { get; set; }
    /// <summary>The item as it read then; the list may change later.</summary>
    public string Item { get; set; } = "";
    public bool Ok { get; set; }
    public string Note { get; set; } = "";
    public DateTime At { get; set; }
    public string User { get; set; } = "";
}

public sealed partial class WorkOrders
{
    public const int MaxDefectNote = 300;

    private static string[] StationItems =>
    [
        L("Transformator: nivo ulja, bez curenja"), L("Transformator: temperatura i zvuk uobičajeni"), L("Izolatori, priključci i sabirnice bez tragova pregrevanja"),
        L("Uzemljenje povezano i neoštećeno"), L("Niskonaponski razvod i osigurači"), L("Vrata, brava, upozorenja i natpisi"), L("Prostorija suva, čista, bez životinja"),
    ];
    private static string[] CableItems =>
    [
        L("Trasa bez iskopa, sleganja i oštećenja"), L("Kablovske glave i spojnice bez tragova pregrevanja"), L("Oznake trase na mestu"),
    ];
    private static string[] LineItems =>
    [
        L("Stubovi uspravni, temelji neoštećeni"), L("Izolatori i provodnici bez oštećenja"), L("Rastinje na sigurnoj udaljenosti"), L("Uzemljenje stubova"),
    ];
    private static string[] SwitchItems =>
    [
        L("Pogon radi, položaj se vidi"), L("Kontakti bez tragova pregrevanja"), L("Blokade i natpisi na mestu"), L("Daljinsko upravljanje i signalizacija (ako postoji)"),
    ];
    private static string[] OtherItems => [L("Stanje opreme bez vidljivih oštećenja"), L("Natpisi i oznake na mestu")];

    /// <summary>What the crew checks on an inspection, by the kind of equipment or by the element of the network.</summary>
    public static IReadOnlyList<string> Checklist(GridModel model, string element, AssetKind? kind) => kind switch
    {
        AssetKind.Cable => CableItems,
        AssetKind.OverheadLine => LineItems,
        AssetKind.CircuitBreaker or AssetKind.LoadBreakSwitch or AssetKind.Protection or AssetKind.RemoteUnit => SwitchItems,
        AssetKind.PowerTransformer or AssetKind.DistributionTransformer or AssetKind.Station => StationItems,
        AssetKind.Other => OtherItems,
        _ when model.Buses.Any(b => b.Id == element) => StationItems,
        _ when model.Branches.Any(b => b.Id == element) => CableItems,
        _ when model.Switches.Any(s => s.Id == element) => SwitchItems,
        _ => OtherItems,
    };

    private async Task<IReadOnlyList<string>> ChecklistAsync(DmsDb db, OrderRow order)
    {
        var kind = order.AssetId is { } asset ? await db.Assets.Where(a => a.Id == asset).Select(a => (AssetKind?)a.Kind).FirstOrDefaultAsync() : null;
        return Checklist(engine.Model, order.Element, kind);
    }

    /// <summary>The checklist of an inspection and what has been answered; null for other orders.</summary>
    public async Task<(IReadOnlyList<string> Items, IReadOnlyList<InspectionAnswerRow> Answers)?> InspectionAsync(OrderRow order)
    {
        if (order.Kind != OrderKind.Inspection) return null;
        await using var db = await factory.CreateDbContextAsync();
        var items = await ChecklistAsync(db, order);
        var answers = await db.Set<InspectionAnswerRow>().AsNoTracking().Where(a => a.OrderId == order.Id).OrderBy(a => a.Position).ToListAsync();
        return (items, answers);
    }

    public Task<CommandResult> AnswerAsync(int id, int position, bool ok, string note, int? version = null) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Kind != OrderKind.Inspection) return new(false, L("Lista pregleda postoji samo za nalog za pregled."));
        if (order.Status != OrderStatus.Working) return new(false, L("Radovi nisu u toku."));
        var items = await ChecklistAsync(db, order);
        if (position < 0 || position >= items.Count) return new(false, L("Nema te stavke."));
        note = note.Trim();
        if (!ok && note.Length == 0) return new(false, L("Upiši kakav je nedostatak."));
        if (note.Length > MaxDefectNote) return new(false, L($"Napomena je duža od {MaxDefectNote} znakova."));
        var row = await db.Set<InspectionAnswerRow>().FirstOrDefaultAsync(a => a.OrderId == id && a.Position == position);
        if (row is null) db.Add(row = new InspectionAnswerRow { OrderId = id, Position = position });
        (row.Item, row.Ok, row.Note, row.At, row.User) = (items[position], ok, note, engine.Snapshot.Time, user);
        return new(true, ok ? L("U redu.") : L("Nedostatak je upisan."));
    }, crew: true, version: version);

    /// <summary>
    /// At the end of an inspection whose checklist was begun: every item must be answered. Defects go into the result and lower the rating the
    /// crew did not give, and a repair order is opened for them.
    /// </summary>
    /// <returns>A refusal, or the text to add to the result, the rating to use and the repair order to open.</returns>
    private async Task<(string? Refusal, string Summary, int? Rating, OrderRow? Repair)> CloseInspectionAsync(DmsDb db, OrderRow order, int? rating, string user)
    {
        if (order.Kind != OrderKind.Inspection) return (null, "", rating, null);
        var items = await ChecklistAsync(db, order);
        var answers = await db.Set<InspectionAnswerRow>().Where(a => a.OrderId == order.Id).ToListAsync();
        // A periodic inspection written down in the office has no list; once the crew begins one, it has to finish it.
        if (answers.Count == 0) return (null, "", rating, null);
        if (items.Count - answers.Count is > 0 and var missing) return (L($"Popuni listu pregleda: nedostaje stavki {missing}."), "", rating, null);
        var defects = answers.Where(a => !a.Ok).OrderBy(a => a.Position).ToList();
        if (defects.Count == 0) return (null, L($" Lista pregleda: svih {items.Count} stavki u redu."), rating, null);
        var list = string.Join("; ", defects.Select(d => $"{d.Item}: {d.Note}"));
        var repair = new OrderRow
        {
            Scope = order.Scope, Kind = OrderKind.Repair, Priority = defects.Count >= 3 ? OrderPriority.High : OrderPriority.Normal, Status = OrderStatus.Open,
            Title = OutageDesk.Clip(L($"Otklanjanje nedostataka sa pregleda {order.Element}").Trim(), 200), Element = order.Element, AssetId = order.AssetId,
            Description = OutageDesk.Clip(L($"Nađeno na pregledu (nalog {order.Id}): {list}"), 2000), CreatedAt = engine.Snapshot.Time, CreatedBy = user,
        };
        Note(repair, user, L($"Nalog otvoren posle pregleda (nalog {order.Id})"));
        return (null, L($" Lista pregleda: nedostataka {defects.Count} od {items.Count}: {list}."), rating ?? Math.Max(1, 5 - defects.Count), repair);
    }
}
