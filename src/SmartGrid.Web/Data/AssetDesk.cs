using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record AssetInput
{
    public string Code { get; set; } = "";
    public AssetKind Kind { get; set; }
    public AssetStatus Status { get; set; }
    public string Name { get; set; } = "";
    public string Element { get; set; } = "";
    public string Location { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Type { get; set; } = "";
    public string Serial { get; set; } = "";
    public int? YearMade { get; set; }
    public DateOnly? InstalledOn { get; set; }
    public DateOnly? RetiredOn { get; set; }
    public double? RatedValue { get; set; }
    public double? LengthKm { get; set; }
    public string Note { get; set; } = "";

    public static AssetInput From(AssetRow a) => new()
    {
        Code = a.Code, Kind = a.Kind, Status = a.Status, Name = a.Name, Element = a.Element, Location = a.Location, Manufacturer = a.Manufacturer, Type = a.Type,
        Serial = a.Serial, YearMade = a.YearMade, InstalledOn = a.InstalledOn, RetiredOn = a.RetiredOn, RatedValue = a.RatedValue, LengthKm = a.LengthKm, Note = a.Note,
    };
}

public sealed class AssetRecordInput
{
    public DateOnly Date { get; set; }
    public AssetRecordKind Kind { get; set; }
    public int? Rating { get; set; }
    public int? PlanId { get; set; }
    public string Text { get; set; } = "";
}

public sealed record AssetResult(bool Ok, string Message, int Id = 0);

/// <summary>
/// Everything people change about the equipment. Dispatchers keep the records, an administrator imports lists and
/// sets the periodic jobs. Every change checks the role. The import is in its own file.
/// </summary>
public sealed partial class AssetDesk(AccessGuard guard, GridHost host, GridEngine engine, WorkFeed feed, AssetReports reports, WorkOrders orders, IDbContextFactory<DmsDb> factory)
{
    public const int MaxOrders = 100;
    private static readonly string[] Administrators = [Roles.Administrator];
    private static AssetResult Gone => new(false, L("Oprema ne postoji."));

    private IReadOnlyDictionary<string, GridElement>? _elements;
    private IReadOnlyDictionary<string, GridElement> Elements => _elements ??= GridElement.ByIdentifier(engine.Model);
    private DateOnly Today => AssetReports.Today(engine);

    // ---- equipment ---------------------------------------------------------------------------

    /// <param name="replaces">The asset whose place the new one takes. It is retired at the same moment.</param>
    public Task<AssetResult> AddAsync(AssetInput input, int? replaces = null) => WriteAsync(Roles.Operators, async (db, user) =>
    {
        AssetRow? old = null;
        if (replaces is { } id)
        {
            old = await FindAsync(db, id);
            if (old is null) return Gone;
            if (old.Status == AssetStatus.Retired) return new(false, L($"{old.Code} je već rashodovano."));
            if (input.Status != AssetStatus.InService || input.InstalledOn is null) return new(false, L("Za zamenu upiši od kada je nova oprema u pogonu."));
            if (old.InstalledOn > input.InstalledOn) return new(false, L($"{old.Code} je u pogonu tek od {Labels.Day(old.InstalledOn)}"));
            if (await OpenOrderAsync(db, id) is { } order) return new(false, L($"Za {old.Code} je otvoren nalog {order}. Prvo ga završi ili otkaži."));
        }
        if (Problem(input) is { } problem) return new(false, problem);
        if (await ClashAsync(db, input, 0, replaces) is { } clash) return new(false, clash);
        var asset = new AssetRow { Scope = engine.Scope, ReplacesId = replaces };
        Fill(asset, input);
        asset.Records.Add(Change(user, old is null ? L("Upisano u evidenciju") : L($"Ugrađeno umesto {old.Code}"), old is null ? null : asset.InstalledOn));
        if (old is not null)
        {
            (old.Status, old.RetiredOn) = (AssetStatus.Retired, input.InstalledOn);
            old.Version++;
            old.Records.Add(Change(user, L($"Rashodovano, zamenjeno sa {asset.Code}"), input.InstalledOn));
        }
        db.Assets.Add(asset);
        await db.SaveChangesAsync();
        host.Audit(user, old is null ? L($"Dodata oprema {asset.Code}") : L($"Oprema {old.Code} zamenjena sa {asset.Code}"));
        return new(true, old is null ? L($"Dodato: {asset.Code}") : L($"{old.Code} je zamenjeno sa {asset.Code}"), asset.Id);
    });

    /// <param name="version">The version the form was filled from.</param>
    public Task<AssetResult> EditAsync(int id, int version, AssetInput input) => WriteAsync(Roles.Operators, async (db, user) =>
    {
        if (await FindAsync(db, id) is not { } asset) return Gone;
        if (asset.Version != version) return new(false, L("Podaci su u međuvremenu izmenjeni. Pogledaj nove pa ponovi."));
        if (Problem(input, asset) is { } problem) return new(false, problem);
        if (await ClashAsync(db, input, id, null) is { } clash) return new(false, clash);
        if (input.Status == AssetStatus.Retired && asset.Status != AssetStatus.Retired && await OpenOrderAsync(db, id) is { } order)
            return new(false, L($"Za ovu opremu je otvoren nalog {order}. Prvo ga završi ili otkaži."));
        Update(asset, input, user);
        await db.SaveChangesAsync();
        host.Audit(user, L($"Izmenjeni podaci opreme {asset.Code}"));
        return new(true, L("Podaci su sačuvani"), id);
    });

    /// <summary>Only for something entered by mistake. Equipment with a history is retired instead.</summary>
    public Task<AssetResult> RemoveAsync(int id) => WriteAsync(Roles.Operators, async (db, user) =>
    {
        if (await FindAsync(db, id) is not { } asset) return Gone;
        if (await db.AssetRecords.AnyAsync(r => r.AssetId == id && r.Kind != AssetRecordKind.Change) || await db.Orders.AnyAsync(o => o.AssetId == id)
            || asset.ReplacesId is not null || await db.Assets.AnyAsync(a => a.ReplacesId == id))
            return new(false, L("Ova oprema ima istoriju, pa ne može da se obriše. Umesto toga je rashoduj."));
        db.AssetRecords.RemoveRange(await db.AssetRecords.Where(r => r.AssetId == id).ToListAsync());
        db.Assets.Remove(asset);
        await db.SaveChangesAsync();
        host.Audit(user, L($"Obrisana pogrešno upisana oprema {asset.Code}"));
        return new(true, L($"{asset.Code} je obrisano"));
    });

    /// <summary>Enters everything that follows from the network and has no equipment yet. What the network does not say stays empty.</summary>
    public Task<AssetResult> AddMissingAsync() => WriteAsync(Roles.Operators, async (db, user) =>
    {
        var missing = (await reports.ReadAsync(engine)).Missing;
        if (missing.Count == 0) return new(false, L("Svi elementi mreže već imaju opremu."));
        var scope = engine.Scope;
        var used = (await db.Assets.Where(a => a.Scope == scope).Select(a => a.Code).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in missing)
        {
            var prefix = p.Kind switch { AssetKind.PowerTransformer => "ET", AssetKind.Station => "TS", AssetKind.Cable => "V", AssetKind.CircuitBreaker => "P", _ => "R" };
            var first = OutageDesk.Clip($"{prefix}-{p.Element}", 50);
            var code = first;
            for (var i = 2; !used.Add(code); i++) code = $"{first}-{i}";
            db.Assets.Add(new()
            {
                Scope = scope, Code = code, Kind = p.Kind, Name = OutageDesk.Clip(p.Name, 150), Element = p.Element, Type = OutageDesk.Clip(p.Type, 100),
                LengthKm = p.LengthKm, RatedValue = p.RatedValue, Records = [Change(user, L("Upisano iz modela mreže"), null)],
            });
        }
        await db.SaveChangesAsync();
        host.Audit(user, L($"Iz modela mreže upisano komada opreme: {missing.Count}"));
        return new(true, L($"Upisano komada opreme: {missing.Count}. Godine, proizvođači i ocene nisu poznati i treba da se dopune."));
    });

    // ---- history -----------------------------------------------------------------------------

    public Task<AssetResult> RecordAsync(int id, AssetRecordInput input) => WriteAsync(Roles.Operators, async (db, user) =>
    {
        if (await FindAsync(db, id) is not { } asset) return Gone;
        if (input.Kind == AssetRecordKind.Change || !Enum.IsDefined(input.Kind)) return new(false, L("Izaberi šta je rađeno."));
        if (string.IsNullOrWhiteSpace(input.Text)) return new(false, L("Upiši šta je rađeno ili utvrđeno."));
        if (input.Date > Today) return new(false, L("Datum ne može da bude u budućnosti."));
        if (input.Date.Year < 1950 || input.Date < asset.InstalledOn) return new(false, L("Datum je pre nego što je oprema ušla u pogon."));
        if (input.Rating is < 1 or > 5) return new(false, L("Ocena mora da bude od 1 do 5."));
        if (input.PlanId is { } plan && (await db.MaintenancePlans.FindAsync(plan))?.AssetKind != asset.Kind) return new(false, L("Periodični posao ne važi za ovu vrstu opreme."));
        db.AssetRecords.Add(new()
        {
            AssetId = id, Date = input.Date, Kind = input.Kind, Rating = input.Rating, PlanId = input.PlanId, Text = OutageDesk.Clip(input.Text, 2000), User = user,
        });
        await db.SaveChangesAsync();
        host.Audit(user, L($"Oprema {asset.Code}, {input.Kind.Text().ToLowerInvariant()} {Labels.Day(input.Date)}{(input.Rating is { } r ? L($", ocena {r}") : "")}"));
        return new(true, L("Zapis je dodat"), id);
    });

    public Task<AssetResult> WithdrawAsync(int id, int record) => WriteAsync(Roles.Operators, async (db, user) =>
    {
        if (await FindAsync(db, id) is not { } asset) return Gone;
        if (await db.AssetRecords.FirstOrDefaultAsync(r => r.Id == record && r.AssetId == id) is not { WithdrawnBy: "" } row) return new(false, L("Zapis ne postoji ili je već povučen."));
        if (row.Kind == AssetRecordKind.Change) return new(false, L("Promene podataka se ne povlače."));
        row.WithdrawnBy = user;
        await db.SaveChangesAsync();
        host.Audit(user, L($"Oprema {asset.Code}: povučen zapis od {Labels.Day(row.Date)}"));
        return new(true, L("Zapis je povučen i više se ne računa"), id);
    });

    // ---- periodic jobs -----------------------------------------------------------------------

    /// <param name="jobs">Asset and plan of every job.</param>
    public async Task<CommandResult> OpenOrdersAsync(IReadOnlyCollection<(int Asset, int Plan)> jobs, DateTime? from)
    {
        if (jobs.Count == 0) return new(false, L("Izaberi bar jedan posao."));
        if (jobs.Count > MaxOrders) return new(false, L($"Odjednom može da se otvori najviše {MaxOrders} naloga."));
        var due = (await reports.ReadAsync(engine)).Jobs.Where(j => jobs.Contains((j.Asset.Id, j.Plan.Id))).ToList();
        if (due.Count == 0) return new(false, L("Izabrani poslovi više ne postoje."));
        var results = await orders.CreateManyAsync([.. due.Select(j => new OrderInput
        {
            Kind = j.Plan.OrderKind, Title = $"{j.Plan.Title}: {j.Asset.Code}", Element = j.Asset.Element, NeedsIsolation = j.Plan.NeedsIsolation,
            Description = string.Join(", ", new[] { j.Asset.Name, j.Asset.Location, L($"rok {Labels.Day(j.DueOn)}") }.Where(t => t != "")),
            PlannedFrom = from, AssetId = j.Asset.Id, PlanId = j.Plan.Id,
        })]);
        var refused = results.Where(r => !r.Ok).ToList();
        var opened = results.Where(r => r.Ok).Select(r => r.Id).ToList();
        var text = opened.Count switch { 0 => L("Nijedan nalog nije otvoren."), 1 => L($"Otvoren je nalog {opened[0]}."), _ => L($"Otvoreno naloga: {opened.Count} (od {opened.Min()} do {opened.Max()}).") };
        return new(opened.Count > 0 && refused.Count == 0, refused.Count == 0 ? text : L($"{text} Odbijeno: {refused.Count}. {string.Join(" ", refused.Select(r => r.Message).Distinct().Take(3))}"));
    }

    /// <summary>An order for a place where faults repeat: a look, or the replacement when it has gone too far.</summary>
    public async Task<CommandResult> OpenRepeatedAsync(string element)
    {
        if ((await reports.RepeatedAsync(engine)).FirstOrDefault(r => string.Equals(r.Element.Id, element, StringComparison.OrdinalIgnoreCase)) is not { } place)
            return new(false, L("Na tom mestu se kvarovi više ne ponavljaju."));
        if (place.Order is { } open) return new(false, L($"Za to mesto je već otvoren nalog {open}."));
        var asset = place.Assets.OrderByDescending(v => v.Assessment.Risk).FirstOrDefault()?.Asset;
        var faults = string.Join(", ", place.Faults.Select(f => L($"{ShowDay(f.Time)}, prekid {f.Outage}")));
        var result = await orders.CreateAsync(new OrderInput
        {
            Kind = place.Kind, Title = $"{place.Proposal}: {place.Element.Name}", Element = place.Element.Id, AssetId = asset?.Id,
            Description = L($"Kvarova u poslednjih {AssetRules.FailureYears} godina: {place.Faults.Count} ({faults}).")
                + (asset is null ? L(" Oprema na tom mestu nije upisana.") : L($" Oprema {asset.Code}.")),
        });
        return result.Ok ? new(true, L($"Otvoren je nalog {result.Id}.")) : new(false, result.Message);
    }

    public Task<AssetResult> SavePlanAsync(MaintenancePlanRow plan) => WriteAsync(Administrators, async (db, user) =>
    {
        var title = OutageDesk.Clip(plan.Title, 80);
        if (title == "") return new(false, L("Upiši šta se radi."));
        if (plan.Months is < 1 or > 600) return new(false, L("Period mora da bude od 1 do 600 meseci."));
        if (plan.OrderKind is not (OrderKind.Inspection or OrderKind.Maintenance)) return new(false, L("Periodični posao je pregled ili održavanje."));
        if (plan.FirstDue.Year is < 2000 or > 2200) return new(false, L("Upiši prvi rok."));
        var row = plan.Id == 0 ? db.MaintenancePlans.Add(new()).Entity : await db.MaintenancePlans.FindAsync(plan.Id);
        if (row is null) return new(false, L("Periodični posao ne postoji."));
        // Records of one job would otherwise count for another kind of equipment.
        if (plan.Id != 0 && row.AssetKind != plan.AssetKind) return new(false, L("Vrsta opreme ne može da se promeni. Dodaj nov periodični posao."));
        (row.AssetKind, row.OrderKind, row.Title, row.Months, row.FirstDue, row.NeedsIsolation, row.Active) =
            (plan.AssetKind, plan.OrderKind, title, plan.Months, plan.FirstDue, plan.NeedsIsolation, plan.Active);
        await db.SaveChangesAsync();
        host.Audit(user, L($"Periodični posao „{title}“, {plan.AssetKind.Text().ToLowerInvariant()}, period {plan.Months} mes.{(plan.Active ? "" : L(", isključen"))}"));
        return new(true, L("Periodični posao je sačuvan"), row.Id);
    });

    /// <param name="years">Null to return to the starting value.</param>
    public Task<AssetResult> SaveLifeAsync(AssetKind kind, int? years) => WriteAsync(Administrators, async (db, user) =>
    {
        if (years is < 1 or > 150) return new(false, L("Očekivani vek mora da bude od 1 do 150 godina."));
        var row = await db.AssetLives.FindAsync(kind);
        if (years is { } value) (row ?? db.AssetLives.Add(new() { Kind = kind }).Entity).Years = value;
        else if (row is not null) db.AssetLives.Remove(row);
        await db.SaveChangesAsync();
        host.Audit(user, L($"Očekivani vek, {kind.Text().ToLowerInvariant()}: {(years ?? AssetRules.DefaultLife(kind))?.ToString() ?? L("nije zadat")}"));
        return new(true, L($"Očekivani vek je sačuvan: {kind.Text().ToLowerInvariant()}"));
    });

    // ---- shared ------------------------------------------------------------------------------

    /// <summary>A switch is one device, while a section may consist of several cables and a station may have several transformers.</summary>
    private static bool IsAlone(AssetRow a) => a.Status == AssetStatus.InService && a.Element != "" && AssetRules.PlaceOf(a.Kind) == ElementKind.Switch;

    /// <param name="old">The data before the change, null for new equipment.</param>
    private string? Problem(AssetInput input, AssetRow? old = null)
    {
        if (string.IsNullOrWhiteSpace(input.Code)) return L("Upiši inventarski broj.");
        if (!Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.Status)) return L("Vrsta ili status nije ispravan.");
        var id = input.Element.Trim();
        if (id != "")
        {
            if (!Elements.TryGetValue(id, out var element))
            {
                // Equipment that is out of use may remember a place that is gone.
                if (input.Status == AssetStatus.InService || old?.Element != id) return L($"„{id}“ nije šifra stanice, deonice ni aparata u mreži.");
            }
            else if (AssetRules.PlaceOf(input.Kind) is { } place && place != element.Kind)
                return L($"{input.Kind.Text()} ide na {place switch { ElementKind.Station => L("stanicu"), ElementKind.Section => L("deonicu"), _ => L("aparat") }}, a {element.Id} to nije.");
            else if (input.Kind is AssetKind.PowerTransformer or AssetKind.DistributionTransformer && engine.Model.Buses[element.Index].IsSource != (input.Kind == AssetKind.PowerTransformer))
                return input.Kind == AssetKind.PowerTransformer ? L("Energetski transformator ide u napojnu TS.") : L("Distributivni transformator ne ide u napojnu TS.");
        }
        else if (input.Status == AssetStatus.InService && string.IsNullOrWhiteSpace(input.Location)) return L("Za opremu u pogonu upiši element mreže ili lokaciju.");
        if (input.YearMade < 1900 || input.YearMade > Today.Year) return L("Godina proizvodnje nije moguća.");
        if (input.InstalledOn > Today || input.InstalledOn?.Year < Math.Max(1900, input.YearMade ?? 0)) return L("Datum ulaska u pogon nije moguć.");
        if (input.RetiredOn > Today || input.RetiredOn < input.InstalledOn) return L("Datum rashodovanja nije moguć.");
        if (input.RetiredOn is not null && input.Status != AssetStatus.Retired) return L("Datum rashodovanja ima samo rashodovana oprema.");
        return !Possible(input.RatedValue) ? L("Naznačena vrednost mora da bude veća od nule.") : !Possible(input.LengthKm) ? L("Dužina mora da bude veća od nule.") : null;

        static bool Possible(double? value) => value is null || (double.IsFinite(value.Value) && value > 0);
    }

    private async Task<string?> ClashAsync(DmsDb db, AssetInput input, int id, int? replaced)
    {
        var (scope, code, element) = (engine.Scope, OutageDesk.Clip(input.Code, 60), input.Element.Trim());
        if (await db.Assets.AnyAsync(a => a.Scope == scope && a.Code == code && a.Id != id)) return L($"Inventarski broj {code} već postoji.");
        if (input.Status != AssetStatus.InService || element == "" || AssetRules.PlaceOf(input.Kind) != ElementKind.Switch) return null;
        element = Elements[element].Id;
        var there = await db.Assets.AsNoTracking().Where(a => a.Scope == scope && a.Element == element && a.Id != id && a.Id != replaced).ToListAsync();
        return there.FirstOrDefault(IsAlone) is { } other ? L($"Na {element} je već u pogonu {other.Code}. Ako je zamenjeno, otvori tu opremu i izaberi „Zameni“.") : null;
    }

    private void Fill(AssetRow asset, AssetInput input)
    {
        var element = input.Element.Trim();
        (asset.Code, asset.Kind, asset.Status) = (OutageDesk.Clip(input.Code, 60), input.Kind, input.Status);
        (asset.Element, asset.Location) = (Elements.GetValueOrDefault(element)?.Id ?? element, OutageDesk.Clip(input.Location, 200));
        asset.Name = OutageDesk.Clip(input.Name, 150) is { Length: > 0 } name ? name : $"{input.Kind.Text()} {asset.Element}".Trim();
        (asset.Manufacturer, asset.Type, asset.Serial) = (OutageDesk.Clip(input.Manufacturer, 100), OutageDesk.Clip(input.Type, 100), OutageDesk.Clip(input.Serial, 100));
        (asset.YearMade, asset.InstalledOn, asset.RatedValue, asset.LengthKm) = (input.YearMade, input.InstalledOn, input.RatedValue, input.LengthKm);
        asset.RetiredOn = input.Status == AssetStatus.Retired ? input.RetiredOn ?? Today : null;
        asset.Note = OutageDesk.Clip(input.Note, 1000);
    }

    /// <summary>Changes the data and writes down what matters later: a new state and a new place.</summary>
    private void Update(AssetRow asset, AssetInput input, string user, string? reason = null)
    {
        var (status, element) = (asset.Status, asset.Element);
        Fill(asset, input);
        asset.Version++;
        var text = string.Join(". ", new[]
        {
            reason, asset.Status == status ? null : L($"Novi status: {asset.Status.Text().ToLowerInvariant()}"),
            asset.Element == element ? null : L($"Novo mesto: {(asset.Element == "" ? L("van mreže") : asset.Element)}, ranije {(element == "" ? L("van mreže") : element)}"),
        }.OfType<string>());
        if (text != "") asset.Records.Add(Change(user, text, null));
    }

    private AssetRecordRow Change(string user, string text, DateOnly? on) => new() { Date = on ?? Today, Kind = AssetRecordKind.Change, Text = text, User = user };

    private async Task<AssetRow?> FindAsync(DmsDb db, int id)
    {
        var scope = engine.Scope;
        return await db.Assets.FirstOrDefaultAsync(a => a.Id == id && a.Scope == scope);
    }

    private static Task<int?> OpenOrderAsync(DmsDb db, int asset) =>
        db.Orders.Where(o => o.AssetId == asset && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => (int?)o.Id).FirstOrDefaultAsync();

    private async Task<AssetResult> WriteAsync(IReadOnlyCollection<string> roles, Func<DmsDb, string, Task<AssetResult>> write)
    {
        if ((await guard.RequireAsync(roles))?.UserName is not { } user) return new(false, OutageDesk.Denied.Message);
        await feed.Gate.WaitAsync();
        try
        {
            if (engine != host.Current) return new(false, OutageDesk.Replaced.Message);
            await using var db = await factory.CreateDbContextAsync();
            var result = await write(db, user);
            if (result.Ok) feed.Notify();
            return result;
        }
        finally
        {
            feed.Gate.Release();
        }
    }
}
