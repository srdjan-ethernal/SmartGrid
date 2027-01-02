using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed class OrderInput
{
    public OrderKind Kind { get; set; }
    public OrderPriority Priority { get; set; } = OrderPriority.Normal;
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Element { get; set; } = "";
    public bool NeedsIsolation { get; set; }
    public DateTime? PlannedFrom { get; set; }
    public DateTime? PlannedTo { get; set; }
    public int? OutageId { get; set; }
    public int? CallId { get; set; }
    public int? AssetId { get; set; }
    public int? PlanId { get; set; }
}

public sealed record OrderResult(bool Ok, string Message, int Id = 0);

/// <summary>
/// Work orders and crews. An order never switches anything and never closes a fault: it only bans switches and
/// refuses to let work begin while the place is not safe. Every change checks the role.
/// </summary>
public sealed partial class WorkOrders(AccessGuard guard, GridHost host, GridEngine engine, WorkFeed feed, IDbContextFactory<DmsDb> factory)
{
    /// <summary>Added to every order for work without voltage. All have to be confirmed before it can be finished.</summary>
    public static readonly string[] IsolationSteps =
    [
        "Mesto rada odvojeno sa svih strana, aparati osigurani od ponovnog uključenja",
        "Utvrđeno beznaponsko stanje na mestu rada",
        "Postavljeno uzemljenje i kratak spoj",
        "Mesto rada ograđeno od delova pod naponom",
        "Posle rada: uklonjeni uzemljenje i alat, svi ljudi su napustili mesto rada",
    ];

    /// <summary>Steps in the order of work. Whatever was added later is still done before the earthing is removed and the people leave.</summary>
    public static IEnumerable<OrderStepRow> InOrder(IEnumerable<OrderStepRow> steps) => steps.OrderBy(s => s.Text == IsolationSteps[^1]).ThenBy(s => s.Id);

    public const int MaxRows = 500;
    private static CommandResult Gone => new(false, L("Nalog ne postoji"));

    // ---- reading -----------------------------------------------------------------------------

    /// <summary>Active orders by urgency, finished ones by number.</summary>
    public async Task<IReadOnlyList<OrderRow>> ListAsync(bool active, string? text = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var query = Query(db).Where(o => (o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled) == active);
        if (text?.Trim() is { Length: > 0 } find)
        {
            var number = int.TryParse(find, out var n) ? n : 0;
            query = query.Where(o => o.Title.Contains(find) || o.Element.Contains(find) || o.Id == number);
        }
        query = active ? query.OrderByDescending(o => o.Priority).ThenBy(o => o.PlannedFrom ?? o.CreatedAt) : query.OrderByDescending(o => o.Id);
        return await query.Take(MaxRows).ToListAsync();
    }

    public async Task<IReadOnlyList<OrderRow>> OfOutageAsync(int outage)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db).Where(o => o.OutageId == outage).OrderBy(o => o.Id).ToListAsync();
    }

    /// <summary>Orders for this equipment, and those for its place in the network.</summary>
    public async Task<IReadOnlyList<OrderRow>> OfAssetAsync(AssetRow asset)
    {
        var (id, element) = (asset.Id, asset.Element);
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db).Where(o => o.AssetId == id || (o.AssetId == null && element != "" && o.Element == element))
            .OrderByDescending(o => o.Id).Take(MaxRows).ToListAsync();
    }

    public async Task<OrderRow?> FindAsync(int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db).AsSplitQuery().Include(o => o.Steps).Include(o => o.Materials).Include(o => o.Log).FirstOrDefaultAsync(o => o.Id == id);
    }

    private IQueryable<OrderRow> Query(DmsDb db)
    {
        var scope = engine.Scope;
        return db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope);
    }

    /// <summary>The last finished order of each crew that names a place in the network, from the newest ones.</summary>
    public async Task<IReadOnlyList<OrderRow>> LastFinishedAsync(DateTime since)
    {
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var done = await db.Orders.AsNoTracking()
            .Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.CrewId != null && o.Element != "" && o.FinishedAt >= since)
            .OrderByDescending(o => o.FinishedAt).Take(MaxRows).ToListAsync();
        return [.. done.DistinctBy(o => o.CrewId)];
    }

    /// <summary>Which crew could be at the place of the order first; null when the order has no place on the map.</summary>
    public async Task<Components.Grid.CrewAdvice?> AdviceAsync(OrderRow order)
    {
        var model = engine.Model;
        if (model.Map is null || GridElement.Find(model, order.Element) is null) return null;
        var (marks, speed, _) = await CrewPictureAsync();
        return Components.Grid.CrewAdvice.Create(model, marks, order, engine.Snapshot.Time, speed);
    }

    /// <summary>Crews that have been at work for long.</summary>
    public async Task<IReadOnlyList<CrewLoad>> TiredAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await CrewRest.FindAsync(db, engine.Scope, engine.Snapshot.Time);
    }

    /// <summary>Where the crews are, how fast they usually travel, and the active orders.</summary>
    public async Task<(Components.Grid.CrewMarks Marks, (double Kmh, int Samples) Speed, IReadOnlyList<OrderRow> Active)> CrewPictureAsync()
    {
        var model = engine.Model;
        var now = engine.Snapshot.Time;
        var (active, crews, last) = (await ListAsync(active: true), await CrewsAsync(), await LastFinishedAsync(now - Components.Grid.CrewMarks.LastPlaceFor));
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var since = now.AddDays(-Components.Grid.CrewAdvice.HistoryDays);
        var history = await db.Orders.AsNoTracking().Include(o => o.Log)
            .Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.CrewId != null && o.Element != "" && o.FinishedAt >= since)
            .OrderByDescending(o => o.FinishedAt).Take(MaxRows).ToListAsync();
        var marks = Components.Grid.CrewMarks.Create(model, now, active, crews, last);
        var tired = (await CrewRest.FindAsync(db, scope, now)).ToDictionary(t => t.Crew.Id, t => t.Hours);
        if (tired.Count > 0) marks = marks with { Crews = [.. marks.Crews.Select(c => tired.TryGetValue(c.Crew.Id, out var hours) ? c with { Tired = hours } : c)] };
        return (marks, Components.Grid.CrewAdvice.Speed(model, history), active);
    }

    public async Task<IReadOnlyList<CrewRow>> CrewsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Crews.AsNoTracking().OrderByDescending(c => c.Active).ThenBy(c => c.Name).ToListAsync();
    }

    /// <summary>Switches that carry a ban of this order now.</summary>
    public IReadOnlyList<Switch> Banned(int order) => [.. engine.Model.Switches.Where(s => engine.Snapshot.TagOrders[s.Index] == order)];

    /// <summary>Why the place is not safe for work, or null.</summary>
    public string? Obstacle(OrderRow order) =>
        !order.NeedsIsolation ? null
        : GridElement.Find(engine.Model, order.Element) is { } element ? engine.WorkObstacle(element, order.Id)
        : L($"Element {order.Element} više ne postoji u mreži");

    // ---- writing an order --------------------------------------------------------------------

    public async Task<OrderResult> CreateAsync(OrderInput input) => (await CreateManyAsync([input]))[0];

    /// <summary>Opens several orders at once. One that is refused does not stop the others.</summary>
    public async Task<IReadOnlyList<OrderResult>> CreateManyAsync(IReadOnlyList<OrderInput> inputs)
    {
        if (await AllowedAsync() is not { } user) return [.. inputs.Select(_ => new OrderResult(false, OutageDesk.Denied.Message))];
        // Two people must not open the same periodic job at the same moment.
        await feed.Gate.WaitAsync();
        try
        {
            var results = new List<OrderResult>();
            foreach (var input in inputs) results.Add(await CreateAsync(input, user));
            if (results.Any(r => r.Ok)) feed.Notify();
            return results;
        }
        finally
        {
            feed.Gate.Release();
        }
    }

    private async Task<OrderResult> CreateAsync(OrderInput input, string user)
    {
        if (engine != host.Current) return new(false, OutageDesk.Replaced.Message);
        if (Problem(input) is { } problem) return new(false, problem);
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (input.OutageId is { } outage && !await db.Outages.AnyAsync(o => o.Id == outage && o.Scope == scope)) return new(false, L("Prekid ne postoji."));
        if (input.AssetId is { } asset)
        {
            if (await db.Assets.FirstOrDefaultAsync(a => a.Id == asset && a.Scope == scope) is not { } row) return new(false, L("Oprema ne postoji."));
            if (row.Status == AssetStatus.Retired) return new(false, L($"{row.Code} je rashodovano."));
            if (input.PlanId is { } plan && await db.Orders.Where(o => o.Scope == scope && o.AssetId == asset && o.PlanId == plan && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
                    .Select(o => (int?)o.Id).FirstOrDefaultAsync() is { } open)
                return new(false, L($"Za {row.Code} je već otvoren nalog {open}."));
        }
        var order = new OrderRow
        {
            Scope = scope, CreatedAt = engine.Snapshot.Time, CreatedBy = user, OutageId = input.OutageId,
            AssetId = input.AssetId, PlanId = input.AssetId is null ? null : input.PlanId,
        };
        Fill(order, input);
        Note(order, user, L("Nalog otvoren"));
        db.Orders.Add(order);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        if (input.CallId is { } call)
            await db.Calls.Where(c => c.Id == call && c.Scope == scope).ExecuteUpdateAsync(u => u.SetProperty(c => c.OrderId, order.Id));
        await transaction.CommitAsync();
        host.Audit(user, L($"Otvoren nalog {order.Id}: {order.Title}"));
        return new(true, L($"Nalog {order.Id} je otvoren"), order.Id);
    }

    /// <param name="version">The version the form was filled from.</param>
    public Task<CommandResult> EditAsync(int id, int version, OrderInput input) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Version != version) return new(false, L("Nalog je u međuvremenu izmenjen. Pogledaj nove podatke pa ponovi."));
        if (!order.IsActive) return new(false, L("Završen nalog ne može da se menja."));
        if (order.Status == OrderStatus.Working) return new(false, L("Radovi su u toku. Prvo ih prekini."));
        if (Problem(input) is { } problem) return new(false, problem);
        var moved = !string.Equals(order.Element, input.Element.Trim(), StringComparison.OrdinalIgnoreCase) || order.NeedsIsolation != input.NeedsIsolation;
        if (moved && Banned(id).Count > 0) return new(false, L("Zbog naloga postoje zabrane na aparatima. Prvo ih ukini, pa promeni mesto rada."));
        if ((moved || order.PlannedFrom != input.PlannedFrom || order.PlannedTo != input.PlannedTo) && await LockedAsync(db, id) is { } locked) return new(false, locked);
        // What was confirmed at one place says nothing about another.
        if (moved)
        {
            foreach (var step in order.Steps) (step.DoneAt, step.DoneBy) = (null, "");
            order.PermissionAskedAt = null;
        }
        Fill(order, input);
        return Complete(order, user, L("Izmenjeni podaci naloga"), L("Nalog je izmenjen"), journal: false);
    });

    private string? Problem(OrderInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) return L("Upiši šta treba da se uradi.");
        var element = GridElement.Find(engine.Model, input.Element);
        if (!string.IsNullOrWhiteSpace(input.Element) && element is null) return L($"„{input.Element.Trim()}“ nije šifra stanice, deonice ni aparata u mreži.");
        if (input.NeedsIsolation)
        {
            if (element is null) return L("Za rad u beznaponskom stanju izaberi stanicu, deonicu ili aparat.");
            if (element.Boundary(engine.Model).Count == 0) return L($"{element.Name} ne može da se odvoji od mreže.");
        }
        if (input is { PlannedFrom: { } from, PlannedTo: { } to } && to <= from) return L("Kraj mora da bude posle početka.");
        return input is { PlannedTo: not null, PlannedFrom: null } ? L("Upiši i početak radova.") : null;
    }

    private void Fill(OrderRow order, OrderInput input)
    {
        var element = GridElement.Find(engine.Model, input.Element);
        (order.Kind, order.Priority) = (input.Kind, input.Priority);
        (order.Title, order.Description) = (OutageDesk.Clip(input.Title, 150), OutageDesk.Clip(input.Description, 2000));
        (order.Element, order.NeedsIsolation) = (element?.Id ?? "", input.NeedsIsolation);
        (order.PlannedFrom, order.PlannedTo) = (input.PlannedFrom, input.PlannedTo);
        order.Isolation = input.NeedsIsolation ? [.. element!.Boundary(engine.Model).Select(sw => engine.Model.Switches[sw].Id)] : [];
        if (input.NeedsIsolation)
            order.Steps.AddRange(IsolationSteps.Where(t => order.Steps.All(s => s.Text != t)).Select(text => new OrderStepRow { Text = text }).ToList());
        else
            order.Steps.RemoveAll(s => IsolationSteps.Contains(s.Text));
    }

    // ---- the course of work ------------------------------------------------------------------

    public Task<CommandResult> AssignAsync(int id, int crewId) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return new(false, L("Nalog je zatvoren."));
        if (order.Status == OrderStatus.Working) return new(false, L("Ekipa radi. Prvo prekini radove."));
        if (await db.Crews.FindAsync(crewId) is not { Active: true } crew) return new(false, L("Izaberi ekipu."));
        order.CrewId = crew.Id;
        (order.Status, order.PermissionAskedAt) = (OrderStatus.Assigned, null);
        return Complete(order, user, $"{LogAssigned}{crew.Name}", L($"Nalog je dodeljen: {crew.Name}"));
    });

    /// <summary>Gives the order to a crew at an hour, from the plan of the day. An hour that is agreed already stays.</summary>
    public Task<CommandResult> ScheduleAsync(int id, int version, int crewId, DateTime from, DateTime to) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Status is not (OrderStatus.Open or OrderStatus.Assigned)) return new(false, L("Nalog je u međuvremenu krenuo ili je zatvoren."));
        if (await db.Crews.FindAsync(crewId) is not { Active: true } crew) return new(false, L("Izaberi ekipu."));
        (order.CrewId, order.Status, order.PermissionAskedAt) = (crew.Id, OrderStatus.Assigned, null);
        if ((order.PlannedFrom is null || order.PlannedFrom < engine.Snapshot.Time) && await LockedAsync(db, id) is null) (order.PlannedFrom, order.PlannedTo) = (from, to);
        return Complete(order, user, $"{LogAssigned}{crew.Name}", L($"Nalog je dodeljen: {crew.Name}"));
    }, version: version);

    public Task<CommandResult> DepartAsync(int id, int? version = null) => ChangeAsync(id, (_, order, user) =>
    {
        if (order.Status != OrderStatus.Assigned) return Refuse(L("Nalog prvo mora da bude dodeljen ekipi."));
        order.Status = OrderStatus.EnRoute;
        return Done(order, user, LogDeparted, L("Ekipa je na putu"), journal: false);
    }, crew: true, version: version);

    /// <summary>Permission to work. The place is checked at this very moment, not when the order was written.</summary>
    public Task<CommandResult> StartAsync(int id) => ChangeAsync(id, BeginWorkAsync, onDuty: true);

    private async Task<CommandResult> BeginWorkAsync(DmsDb db, OrderRow order, string user)
    {
        var id = order.Id;
        if (order.Status is not (OrderStatus.Assigned or OrderStatus.EnRoute)) return new(false, L("Nalog prvo mora da bude dodeljen ekipi."));
        var (scope, crew) = (order.Scope, order.CrewId);
        if (await db.Orders.Where(o => o.Scope == scope && o.Id != id && o.CrewId == crew && o.Status == OrderStatus.Working)
                .Select(o => (int?)o.Id).FirstOrDefaultAsync() is { } other)
            return new(false, L($"Ekipa već radi po nalogu {other}."));
        if (Obstacle(order) is { } obstacle) return new(false, L($"Rad ne sme da počne: {obstacle}."));
        (order.Status, order.PermissionAskedAt) = (OrderStatus.Working, null);
        order.StartedAt ??= engine.Snapshot.Time;
        return Complete(order, user, order.NeedsIsolation ? L("Izdata dozvola za rad, mesto rada je obezbeđeno") : L("Radovi počeli"), L("Radovi su počeli"));
    }

    /// <summary>The crew has left the place of work without finishing.</summary>
    public Task<CommandResult> PauseAsync(int id, string reason, int? version = null) => ChangeAsync(id, (_, order, user) =>
    {
        if (order.Status != OrderStatus.Working) return Refuse(L("Radovi nisu u toku."));
        if (string.IsNullOrWhiteSpace(reason)) return Refuse(L("Upiši zašto su radovi prekinuti."));
        order.Status = OrderStatus.Assigned;
        // The earthing has been removed, so everything has to be checked again before the next start.
        foreach (var step in order.Steps.Where(s => IsolationSteps.Contains(s.Text))) (step.DoneAt, step.DoneBy) = (null, "");
        return Done(order, user, L($"Radovi prekinuti, ekipa je napustila mesto rada: {OutageDesk.Clip(reason, 300)}"), L("Radovi su prekinuti"));
    }, crew: true, version: version);

    /// <param name="rating">Condition of the equipment after the work, from 1 to 5, if the crew has judged it.</param>
    /// <param name="materials">Added together with the end of the work.</param>
    /// <param name="read">The crew has let the system fill the form from its sentence, and then corrected it.</param>
    /// <param name="cause">What the crew has found. It is taken over for the outage only if nobody has entered a cause yet.</param>
    public Task<CommandResult> FinishAsync(int id, string result, double personHours, int? rating = null, OutageCause? cause = null, int? version = null,
        IReadOnlyList<FilledMaterial>? materials = null, bool read = false) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Status != OrderStatus.Working) return new(false, L("Radovi nisu u toku."));
        if (string.IsNullOrWhiteSpace(result)) return new(false, L("Upiši šta je urađeno."));
        if (personHours is < 0 or > 10000 || !double.IsFinite(personHours)) return new(false, L("Broj radnih sati nije ispravan."));
        if (order.Steps.Count(s => s.DoneAt is null) is > 0 and var open) return new(false, L($"Nije potvrđeno koraka: {open}."));
        if (rating is < 1 or > 5) return new(false, L("Ocena mora da bude od 1 do 5."));
        if (materials is { Count: > MaxMaterials } || materials?.Any(m => string.IsNullOrWhiteSpace(m.Name) || !(m.Quantity > 0) || !double.IsFinite(m.Quantity)) == true) return new(false, L("Količina mora da bude veća od nule."));
        if (cause is { } found and not OutageCause.Unknown)
        {
            if (found == OutageCause.Planned || !Enum.IsDefined(found)) return new(false, L("Izaberi uzrok kvara."));
            if (order.OutageId is not { } number || await db.Outages.FirstOrDefaultAsync(o => o.Id == number && o.Scope == order.Scope) is not { } outage)
                return new(false, L("Nalog nije vezan za prekid, pa uzrok nema gde da se upiše."));
            Note(order, user, L($"Nađen uzrok: {found.Text()}"));
            if (outage.Cause == OutageCause.Unknown)
            {
                outage.Cause = found;
                host.Audit(user, L($"Prekid {number}, uzrok: {found.Text()} (našla ekipa, nalog {id})"));
            }
        }
        var (refusal, inspected, judged, repair) = await CloseInspectionAsync(db, order, rating, user);
        if (refusal is not null) return new(false, refusal);
        rating = judged;
        foreach (var m in materials ?? [])
        {
            var (row, _) = await TakeAsync(db, order, m.Name, m.Quantity, m.Unit, user);
            Note(order, user, L($"Materijal: {row.Name}, {row.Quantity:0.###} {row.Unit}{(row.StockItemId is null ? "" : L(", iz magacina"))}"));
        }
        if (read) db.Proposals.Add(await ReadExampleAsync(db, order, result, personHours, cause, materials ?? [], user));
        if (await JobDesk.ExampleAsync(db, engine, order, personHours, user) is { } example) db.Proposals.Add(example);
        (order.Status, order.Result, order.PersonHours, order.FinishedAt) = (OrderStatus.Done, OutageDesk.Clip(result.Trim() + inspected, 2000), personHours, engine.Snapshot.Time);
        if (repair is not null)
        {
            db.Orders.Add(repair);
            host.Audit(user, L($"Nalog {id}: posle pregleda otvoren nalog za otklanjanje nedostataka ({order.Element})"));
        }
        if (order.AssetId is { } asset)
            db.AssetRecords.Add(new()
            {
                AssetId = asset, Date = DateOnly.FromDateTime(engine.Snapshot.Time), Text = order.Result, Rating = rating, User = user,
                PlanId = order.PlanId, OrderId = order.Id, OutageId = order.OutageId,
                Kind = order.Kind switch { OrderKind.Repair => AssetRecordKind.Repair, OrderKind.Inspection => AssetRecordKind.Inspection, _ => AssetRecordKind.Maintenance },
            });
        return Complete(order, user, L("Radovi završeni"),
            (Banned(id).Count > 0 ? L("Nalog je završen. Zabrane na aparatima važe dok ih dispečer ne ukine.") : L("Nalog je završen"))
            + (repair is null ? "" : L(". Za nedostatke je otvoren nalog za otklanjanje.")));
    }, crew: true, version: version);

    public Task<CommandResult> CancelAsync(int id, string reason) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return new(false, L("Nalog je već zatvoren."));
        if (order.Status == OrderStatus.Working) return new(false, L("Radovi su u toku. Prvo ih prekini."));
        if (Banned(id).Count > 0) return new(false, L("Prvo ukini zabrane na aparatima."));
        if (string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši zašto se nalog otkazuje."));
        if (engine.Snapshot.Plans.Any(p => p.Status == PlanStatus.Executing && p.Work?.Order == id)) return new(false, L("Isključenje za ovaj nalog se izvršava. Sačekaj kraj ili ga prekini."));
        await ClosePlanAsync(db, order, engine.Snapshot.Time);
        order.PermissionAskedAt = null;
        (order.Status, order.Result, order.FinishedAt) = (OrderStatus.Cancelled, OutageDesk.Clip(reason, 2000), engine.Snapshot.Time);
        return Complete(order, user, L("Otkazan"), L("Nalog je otkazan"));
    });

    /// <summary>Bans every switch around the place of work. They have to be open already.</summary>
    public Task<CommandResult> SecureAsync(int id) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return new(false, L("Nalog je zatvoren."));
        if (!order.NeedsIsolation) return new(false, L("Ovaj nalog ne traži beznaponsko stanje."));
        if (GridElement.Find(engine.Model, order.Element) is not { } element) return new(false, L($"Element {order.Element} više ne postoji u mreži."));
        var plan = await PlanOfAsync(db, id);
        if (plan is { Status: WorkPlanStatus.Draft or WorkPlanStatus.Submitted }) return new(false, L("Isključenje za ovaj nalog još nije odobreno."));
        var boundary = element.Boundary(engine.Model);
        var secured = engine.Secure(boundary, id, L($"Nalog {id}: {order.Title}"), user);
        if (!secured.Ok) return secured;
        // The dispatcher has switched by hand instead of with the program.
        if (plan is { Status: WorkPlanStatus.Approved }) (plan.Status, plan.StartedAt) = (WorkPlanStatus.Active, engine.Snapshot.Time);
        order.Isolation = [.. boundary.Select(sw => engine.Model.Switches[sw].Id)];
        return Complete(order, user, L($"Postavljene zabrane: {string.Join(", ", order.Isolation)}"), secured.Message, journal: false);
    }, onDuty: true);

    public Task<CommandResult> ReleaseAsync(int id) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Status == OrderStatus.Working) return new(false, L("Ekipa radi. Zabrane mogu da se ukinu tek kada radovi budu završeni ili prekinuti."));
        var names = string.Join(", ", Banned(id).Select(s => s.Id));
        if (names == "") return new(false, L("Nalog nema zabrana."));
        var released = engine.Release(id, user);
        if (!released.Ok) return released;
        if (!order.IsActive) await ClosePlanAsync(db, order, engine.Snapshot.Time);
        return Complete(order, user, L($"Ukinute zabrane: {names}"), released.Message, journal: false);
    }, onDuty: true);

    // ---- contents ----------------------------------------------------------------------------

    public Task<CommandResult> AddStepAsync(int id, string text) => ChangeAsync(id, (_, order, user) =>
    {
        if (!order.IsActive) return Refuse(L("Nalog je zatvoren."));
        if (string.IsNullOrWhiteSpace(text)) return Refuse(L("Upiši korak."));
        order.Steps.Add(new() { Text = OutageDesk.Clip(text, 300) });
        return Done(order, user, L($"Dodat korak: {OutageDesk.Clip(text, 300)}"), L("Korak je dodat"), journal: false);
    });

    public Task<CommandResult> SetStepAsync(int id, int step, bool done, int? version = null) => ChangeAsync(id, (_, order, user) =>
    {
        // Steps describe the place of work, so they mean something only while somebody is there.
        if (order.Status != OrderStatus.Working) return Refuse(L("Koraci se potvrđuju dok radovi traju."));
        if (order.Steps.Find(s => s.Id == step) is not { } row) return Refuse(L("Korak ne postoji."));
        (row.DoneAt, row.DoneBy) = done ? (engine.Snapshot.Time, user) : ((DateTime?)null, "");
        return Done(order, user, L($"{(done ? L("Potvrđeno") : L("Poništeno"))}: {row.Text}"), done ? L("Korak je potvrđen") : L("Potvrda je poništena"), journal: false);
    }, crew: true, version: version);

    /// <summary>A material whose name is on the list of the warehouse is taken from it; in real work what is on hand goes down.</summary>
    public Task<CommandResult> AddMaterialAsync(int id, string name, double quantity, string unit, int? version = null) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return await Refuse(L("Nalog je zatvoren."));
        if (string.IsNullOrWhiteSpace(name)) return await Refuse(L("Upiši naziv materijala."));
        if (!(quantity > 0) || !double.IsFinite(quantity)) return await Refuse(L("Količina mora da bude veća od nule."));
        var (row, note) = await TakeAsync(db, order, name, quantity, unit, user);
        var fromStock = row.StockItemId is null ? "" : L(", iz magacina");
        var done = await Done(order, user, L($"Materijal: {row.Name}, {row.Quantity:0.###} {row.Unit}{fromStock}"), L("Materijal je dodat"), journal: false);
        return done.Ok && note != "" ? done with { Message = done.Message + "." + note } : done;
    }, crew: true, version: version);

    /// <summary>Writes the material on the order and takes it from the warehouse, when it is on its list.</summary>
    private static async Task<(OrderMaterialRow Row, string Note)> TakeAsync(DmsDb db, OrderRow order, string name, double quantity, string unit, string user)
    {
        var row = new OrderMaterialRow { Name = OutageDesk.Clip(name.Trim(), 150), Quantity = quantity, Unit = OutageDesk.Clip(unit, 20) };
        var note = "";
        if (await StockBook.FindAsync(db, row.Name) is { } item)
        {
            row.StockItemId = item.Id;
            if (row.Unit == "") row.Unit = item.Unit;
            StockBook.Move(db, item, order.Scope, -quantity, order.Id, $"nalog {order.Id}", user);
            if (order.Scope == "live" && item.Quantity < 0) note = L($" U magacinu sada piše {item.Quantity:0.###} {item.Unit}: proveri stanje.");
        }
        order.Materials.Add(row);
        return (row, note);
    }

    public Task<CommandResult> RemoveMaterialAsync(int id, int material, int? version = null) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return await Refuse(L("Nalog je zatvoren."));
        if (order.Materials.Find(m => m.Id == material) is not { } row) return await Refuse(L("Stavka ne postoji."));
        if (row.StockItemId is { } stock && await db.StockItems.FindAsync(stock) is { } item)
            StockBook.Move(db, item, order.Scope, row.Quantity, order.Id, $"vraćeno sa naloga {order.Id}", user);
        order.Materials.Remove(row);
        return await Done(order, user, L($"Uklonjen materijal: {row.Name}, {row.Quantity:0.###} {row.Unit}"), L("Stavka je uklonjena"), journal: false);
    }, crew: true, version: version);

    /// <summary>
    /// The crew found the fault of the order this far along the section from the station the calculation measures from
    /// (or from the start of the section, when the system had no place). Kept beside the calculated place, to learn how good it is.
    /// </summary>
    public Task<CommandResult> ReportFaultPlaceAsync(int id, double metres, int? version = null) => ChangeAsync(id, (db, order, user) =>
    {
        if (!order.IsActive) return Refuse(L("Nalog je zatvoren."));
        if (order.OutageId is null || GridElement.Find(engine.Model, order.Element) is not { Kind: ElementKind.Section } place) return Refuse(L("Nalog nije za kvar na deonici."));
        var branch = engine.Model.Branches[place.Index];
        var pin = FaultFindings.Pinned(engine.Snapshot, branch.Id);
        if (!double.IsFinite(metres) || metres < 0 || metres > branch.LengthKm * 1000 * 1.2) return Refuse(L($"Upiši koliko metara od {pin?.FromBus ?? engine.Model.Buses[branch.From].Id} je kvar, najviše {branch.LengthKm * 1200:N0} m."));
        var from = pin?.FromBus ?? engine.Model.Buses[branch.From].Id;
        db.FaultFindings.Add(new FaultFindingRow
        {
            Scope = order.Scope, OrderId = order.Id, Section = branch.Id, FromBus = from, LengthKm = branch.LengthKm,
            ComputedKm = pin?.AlongKm, FoundKm = metres / 1000, Source = pin?.Source ?? "", At = DateTime.UtcNow, By = user,
        });
        var compare = pin is null ? "" : L($" (proračun {pin.AlongKm * 1000:N0} m, razlika {metres - pin.AlongKm * 1000:+#,0;-#,0;0} m)");
        return Done(order, user, L($"Kvar nađen {metres:N0} m od {from}{compare}"), L("Mesto kvara je zapisano"));
    }, crew: true, version: version, after: () => FaultFindings.LearnAsync(factory, engine));

    public Task<FindingAccuracy> FaultAccuracyAsync() => FaultFindings.AccuracyAsync(factory, engine.Scope);

    public Task<CommandResult> AddNoteAsync(int id, string text, int? version = null) => ChangeAsync(id, (_, order, user) =>
        string.IsNullOrWhiteSpace(text) ? Refuse(L("Upiši belešku.")) : Done(order, user, OutageDesk.Clip(text, 1000), "Beleška je dodata", journal: false), crew: true, version: version);

    // ---- crews -------------------------------------------------------------------------------

    /// <param name="id">0 for a new crew.</param>
    public async Task<CommandResult> SaveCrewAsync(int id, string name, string members, string phone, bool active)
    {
        if (await AllowedAsync() is not { } user) return OutageDesk.Denied;
        name = OutageDesk.Clip(name, 80);
        if (name == "") return new(false, L("Upiši naziv ekipe."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Crews.AnyAsync(c => c.Name == name && c.Id != id)) return new(false, L($"Ekipa {name} već postoji."));
        var crew = id == 0 ? db.Crews.Add(new CrewRow()).Entity : await db.Crews.FindAsync(id);
        if (crew is null) return new(false, L("Ekipa ne postoji."));
        if (crew.Active && !active && await db.Orders.AnyAsync(o => o.CrewId == id && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled))
            return new(false, L("Ekipa ima otvorene naloge."));
        (crew.Name, crew.Members, crew.Phone, crew.Active) = (name, OutageDesk.Clip(members, 300), OutageDesk.Clip(phone, 40), active);
        await db.SaveChangesAsync();
        host.Audit(user, id == 0 ? L($"Dodata ekipa {name}") : L($"Izmenjeni podaci ekipe {name}"));
        feed.Notify();
        return new(true, L("Ekipa je sačuvana"));
    }

    // ---- shared ------------------------------------------------------------------------------

    /// <param name="crew">The crew that has the order may do this too. The rules about duty and command networks are not for it.</param>
    /// <param name="version">What the user was looking at. A repeated or late request then changes nothing.</param>
    /// <param name="after">Runs once the change is saved, outside the gate.</param>
    private async Task<CommandResult> ChangeAsync(int id, Func<DmsDb, OrderRow, string, Task<CommandResult>> change, bool onDuty = false, bool crew = false, int? version = null,
        Func<Task>? after = null)
    {
        var result = await ChangeCoreAsync(id, change, onDuty, crew, version);
        if (result.Ok && after is not null) await after();
        return result;
    }

    private async Task<CommandResult> ChangeCoreAsync(int id, Func<DmsDb, OrderRow, string, Task<CommandResult>> change, bool onDuty, bool crew, int? version)
    {
        var member = crew ? await guard.RequireAsync([Roles.Crew]) : null;
        var (allowed, refusal) = member is not null ? (member, null) : await guard.OperatorAsync(offDuty: !onDuty);
        if (allowed?.UserName is not { } user) return new(false, refusal!);
        await feed.Gate.WaitAsync();
        try
        {
            if (engine != host.Current) return OutageDesk.Replaced;
            var scope = engine.Scope;
            await using var db = await factory.CreateDbContextAsync();
            var order = await db.Orders.AsSplitQuery().Include(o => o.Steps).Include(o => o.Materials).FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope);
            if (order is null) return Gone;
            if (member is not null && (member.CrewId is not { } mine || order.CrewId != mine)) return new(false, L("Nalog nije dodeljen tvojoj ekipi. Pozovi dispečera."));
            if (version is { } seen && order.Version != seen) return new(false, L("Nalog je u međuvremenu izmenjen. Pogledaj novo stanje, pa ponovi ako je i dalje potrebno."));
            var result = await change(db, order, user);
            if (!result.Ok) return result;
            order.Version++;
            await db.SaveChangesAsync();
            feed.Notify();
            return result;
        }
        finally
        {
            feed.Gate.Release();
        }
    }

    private static Task<CommandResult> Refuse(string message) => Task.FromResult(new CommandResult(false, message));

    private Task<CommandResult> Done(OrderRow order, string user, string log, string message, bool journal = true) =>
        Task.FromResult(Complete(order, user, log, message, journal));

    /// <param name="journal">False for details that only matter inside the order, or that the engine has written down itself.</param>
    private CommandResult Complete(OrderRow order, string user, string log, string message, bool journal = true)
    {
        Note(order, user, log);
        if (journal) host.Audit(user, L($"Nalog {order.Id}: {LogText(log)}"));
        return new(true, message);
    }

    /// <summary>Beginnings of the log entries that mark the course of the crew, for the review after a fault.</summary>
    public const string LogAssigned = "Dodeljen: ", LogDeparted = "Ekipa krenula", LogArrived = "Ekipa je na mestu";

    /// <summary>A log entry as people read it: the marks above are kept in one language, whatever the installation speaks.</summary>
    public static string LogText(string text) =>
        text.StartsWith(LogAssigned, StringComparison.Ordinal) ? $"{L("Dodeljen")}: {text[LogAssigned.Length..]}"
        : text == LogDeparted ? L("Ekipa je krenula")
        : text == LogArrived ? L("Ekipa je na mestu")
        : text == $"{LogArrived} i traži dozvolu za rad" ? L("Ekipa je na mestu i traži dozvolu za rad")
        : text;

    private void Note(OrderRow order, string user, string text) =>
        order.Log.Add(new() { Time = engine.Snapshot.Time, RecordedAt = DateTime.UtcNow, User = user, Text = text });

    private async Task<string?> AllowedAsync() => (await guard.RequireAsync(Roles.Operators))?.UserName;
}
