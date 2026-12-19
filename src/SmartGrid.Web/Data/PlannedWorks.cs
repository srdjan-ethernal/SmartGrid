using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum WorkPlanStatus { Draft, Submitted, Approved, Active, Completed, Cancelled }

/// <summary>
/// The planned outage of one work order: what will be switched, who stays without supply, who has approved it and
/// whether the customers know. The place and the time are those of the order.
/// </summary>
public sealed class WorkPlanRow
{
    public int Id { get; set; }
    public int OrderId { get; set; }
    public string Scope { get; set; } = "";
    public WorkPlanStatus Status { get; set; }
    /// <summary>A <see cref="WorkProgram"/>. What was approved stays here as it was.</summary>
    public string ProgramJson { get; set; } = "";
    /// <summary>Every switch of the program, also those for the return. An outage made by one of them was planned.</summary>
    public List<string> Switches { get; set; } = [];
    public string SubmittedBy { get; set; } = "";
    public string ApprovedBy { get; set; } = "";
    /// <summary>Why it was returned, or why a new calculation was needed.</summary>
    public string Comment { get; set; } = "";
    public DateTime? NoticeAt { get; set; }
    public string NoticeBy { get; set; } = "";
    /// <summary>When the switching was prepared for the first time.</summary>
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    public WorkProgram? Program => ProgramJson == "" ? null : JsonSerializer.Deserialize<WorkProgram>(ProgramJson);

    public void Keep(WorkProgram program)
    {
        ProgramJson = JsonSerializer.Serialize(program);
        Switches = SwitchesOf(program);
    }

    public static List<string> SwitchesOf(WorkProgram program) =>
        [.. program.Steps.Concat(program.Return).Select(s => s.Switch).Concat(program.Bans).Distinct()];
}

public sealed record PlannedOutage(OrderRow Order, WorkPlanRow? Plan)
{
    public WorkProgram? Program { get; } = Plan?.Program;
    public WorkPlanStatus Status => Plan?.Status ?? WorkPlanStatus.Draft;
    /// <summary>The order was changed after the calculation.</summary>
    public bool IsStale => Program is { } p && Status == WorkPlanStatus.Draft && (p.Element != Order.Element || p.From != Order.PlannedFrom || p.To != Order.PlannedTo);
    /// <summary>The customers have not been told yet.</summary>
    public bool NeedsNotice => Plan is { NoticeAt: null, Status: WorkPlanStatus.Approved } && Program is { } p && p.CustomersDark + p.CustomersBrief > 0;
}

/// <param name="Problem">Null when the work can be done at that time.</param>
public sealed record WorkTime(DateTime From, DateTime To, WorkProgram? Program, string? Problem);

public static class WorkPlanLabels
{
    public static string Text(this WorkPlanStatus status) => status switch
    {
        WorkPlanStatus.Submitted => L("Čeka odobrenje"),
        WorkPlanStatus.Approved => L("Odobreno"),
        WorkPlanStatus.Active => L("U toku"),
        WorkPlanStatus.Completed => L("Završeno"),
        WorkPlanStatus.Cancelled => L("Otkazano"),
        _ => L("U pripremi"),
    };
}

// Planned outages. The order says where and when, this part says how the network gets there and back.
public sealed partial class WorkOrders
{
    public const int DefaultNoticeHours = 48;
    /// <summary>Switching may begin this much before the announced time without a reason.</summary>
    public static readonly TimeSpan EarlyStart = TimeSpan.FromMinutes(15);
    /// <summary>Hours of the day offered for comparison.</summary>
    private const int FirstHour = 5, LastHour = 22;

    // ---- reading -----------------------------------------------------------------------------

    /// <summary>All work without voltage whose time touches the period.</summary>
    public async Task<IReadOnlyList<PlannedOutage>> PlannedAsync(DateTime from, DateTime to)
    {
        await using var db = await factory.CreateDbContextAsync();
        var orders = await Query(db).Where(o => o.NeedsIsolation && o.PlannedFrom != null && o.PlannedFrom < to && (o.PlannedTo ?? o.PlannedFrom) >= from)
            .OrderBy(o => o.PlannedFrom).ThenBy(o => o.Id).Take(MaxRows).ToListAsync();
        return await WithPlansAsync(db, orders);
    }

    /// <summary>What waits for an approval and what goes on now, whenever it was planned for.</summary>
    public async Task<IReadOnlyList<PlannedOutage>> WaitingAsync()
    {
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var ids = await db.WorkPlans.Where(p => p.Scope == scope && (p.Status == WorkPlanStatus.Submitted || p.Status == WorkPlanStatus.Active)).Select(p => p.OrderId).ToListAsync();
        return await WithPlansAsync(db, await Query(db).Where(o => ids.Contains(o.Id)).OrderBy(o => o.PlannedFrom).ToListAsync());
    }

    public async Task<int> CountSubmittedAsync()
    {
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        return await db.WorkPlans.CountAsync(p => p.Scope == scope && p.Status == WorkPlanStatus.Submitted);
    }

    public async Task<PlannedOutage?> PlannedOfAsync(int order)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db).Include(o => o.Log).FirstOrDefaultAsync(o => o.Id == order) is { } row ? (await WithPlansAsync(db, [row]))[0] : null;
    }

    /// <summary>The announcement of the outage, from the calculated program. Null without a program.</summary>
    public async Task<OutageNotice?> NoticeAsync(int order)
    {
        if (await PlannedOfAsync(order) is not { Program: { } program } work) return null;
        var ids = program.Dark.Concat(program.Brief).Select(s => s.Id).Distinct().ToList();
        await using var db = await factory.CreateDbContextAsync();
        var areas = await db.StationAreas.AsNoTracking().Where(a => ids.Contains(a.Station)).ToListAsync();
        var customers = await db.KeyCustomers.AsNoTracking().Where(c => ids.Contains(c.Station)).ToListAsync();
        var mode = host.World.Mode;
        return OutageNotice.Create(work, program, areas, customers, SampleGrid.Shown(engine.Model.Name), mode, ScadaAdministration.Name(mode), DateTime.Now);
    }

    /// <summary>Other works at the same time that use some of the same switches, so that whoever approves can compare them.</summary>
    public async Task<IReadOnlyList<PlannedOutage>> CollidingAsync(PlannedOutage work)
    {
        if (work.Order is not { PlannedFrom: { } from, PlannedTo: { } to } || work.Plan is not { } plan) return [];
        return [.. (await PlannedAsync(from, to)).Where(o => o.Order.Id != work.Order.Id && o.Plan is { Status: not (WorkPlanStatus.Cancelled or WorkPlanStatus.Completed) } other
            && other.Switches.Intersect(plan.Switches).Any())];
    }

    private static async Task<IReadOnlyList<PlannedOutage>> WithPlansAsync(DmsDb db, List<OrderRow> orders)
    {
        var ids = orders.Select(o => o.Id).ToList();
        var plans = await db.WorkPlans.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToDictionaryAsync(p => p.OrderId);
        return [.. orders.Select(o => new PlannedOutage(o, plans.GetValueOrDefault(o.Id)))];
    }

    public async Task<int> NoticeHoursAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await NoticeHoursAsync(db);
    }

    private static async Task<int> NoticeHoursAsync(DmsDb db) =>
        int.TryParse((await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == SettingRow.NoticeHours))?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            ? hours : DefaultNoticeHours;

    public async Task<CommandResult> SetNoticeHoursAsync(int hours)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return OutageDesk.Denied;
        if (hours is < 0 or > 720) return new(false, L("Rok može da bude od 0 do 720 sati."));
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Settings.FindAsync(SettingRow.NoticeHours) ?? db.Settings.Add(new() { Key = SettingRow.NoticeHours }).Entity;
        row.Value = hours.ToString(CultureInfo.InvariantCulture);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Rok za obaveštavanje potrošača o planiranim radovima: {hours} h"));
        feed.Notify();
        return new(true, L("Rok je sačuvan"));
    }

    // ---- calculation -------------------------------------------------------------------------

    /// <summary>Approved works that go on at the same time. Those not approved yet do not bind anybody.</summary>
    private static async Task<List<(DateTime From, DateTime To, WorkProgram Program)>> OthersAsync(DmsDb db, string scope, int order, DateTime from, DateTime to)
    {
        var rows = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.OrderId != order && (p.Status == WorkPlanStatus.Approved || p.Status == WorkPlanStatus.Active))
            .Join(db.Orders.Where(o => o.PlannedFrom < to && o.PlannedTo > from), p => p.OrderId, o => o.Id, (p, o) => new { Plan = p, o.PlannedFrom, o.PlannedTo })
            .OrderBy(x => x.Plan.OrderId).ToListAsync();
        return [.. rows.Select(r => (r.PlannedFrom!.Value, r.PlannedTo!.Value, r.Plan.Program!))];
    }

    private string? CannotPlan(OrderRow order) =>
        !order.IsActive ? L("Nalog je zatvoren.")
        : !order.NeedsIsolation ? L("Ovaj nalog ne traži beznaponsko stanje.")
        : order.PlannedFrom is null || order.PlannedTo is null ? L("Upiši u nalog početak i kraj radova.")
        : GridElement.Find(engine.Model, order.Element) is null ? L($"Element {order.Element} više ne postoji u mreži.") : null;

    private (WorkProgram? Program, string? Problem) Calculate(string element, DateTime from, DateTime to,
        IEnumerable<(DateTime From, DateTime To, WorkProgram Program)> others, bool quick = false) =>
        engine.PlanWork(GridElement.Find(engine.Model, element)!, from, to, [.. others.Where(o => o.From < to && o.To > from).Select(o => o.Program)], quick);

    /// <summary>Calculates the program for the time in the order. It stays a draft until somebody sends it for approval.</summary>
    public async Task<CommandResult> CalculateAsync(int id)
    {
        if (await AllowedAsync() is null) return OutageDesk.Denied;
        OrderRow? order;
        List<(DateTime, DateTime, WorkProgram)> others;
        await using (var db = await factory.CreateDbContextAsync())
        {
            order = await Query(db).FirstOrDefaultAsync(o => o.Id == id);
            if (order is null) return Gone;
            if (CannotPlan(order) is { } reason) return new(false, reason);
            others = await OthersAsync(db, order.Scope, id, order.PlannedFrom!.Value, order.PlannedTo!.Value);
        }
        // Outside the gate, because other people must be able to work on their orders meanwhile.
        var (program, problem) = await Task.Run(() => Calculate(order.Element, order.PlannedFrom.Value, order.PlannedTo.Value, others));
        if (program is null) return new(false, problem!);
        return await ChangeAsync(id, async (db, current, user) =>
        {
            if ((current.Element, current.PlannedFrom, current.PlannedTo, current.NeedsIsolation) != (order.Element, order.PlannedFrom, order.PlannedTo, true) || !current.IsActive)
                return new(false, L("Nalog je u međuvremenu izmenjen. Ponovi računanje."));
            var plan = await PlanOfAsync(db, id);
            if (plan is not null and not { Status: WorkPlanStatus.Draft }) return new(false, L($"Isključenje je već u stanju: {plan.Status.Text().ToLowerInvariant()}."));
            plan ??= db.WorkPlans.Add(new() { OrderId = id, Scope = current.Scope }).Entity;
            plan.Keep(program);
            return Complete(current, user, L($"Izračunato isključenje: {program.Steps.Count} manipulacija, bez napona {program.CustomersDark} potrošača"), L("Program isključenja je izračunat"), journal: false);
        });
    }

    /// <summary>The same work at every full hour of a day, so that the best one can be chosen.</summary>
    public async Task<IReadOnlyList<WorkTime>> TimesAsync(int id, DateOnly day)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await Query(db).FirstOrDefaultAsync(o => o.Id == id) is not { } order || CannotPlan(order) is not null) return [];
        var length = order.PlannedTo!.Value - order.PlannedFrom!.Value;
        var others = await OthersAsync(db, order.Scope, id, day.ToDateTime(new(FirstHour, 0)), day.ToDateTime(new(LastHour, 0)) + length);
        return await Task.Run(() => Enumerable.Range(FirstHour, LastHour - FirstHour + 1).AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(hour =>
        {
            var from = day.ToDateTime(new(hour, 0));
            var (program, problem) = Calculate(order.Element, from, from + length, others, quick: true);
            return new WorkTime(from, from + length, program, problem);
        }).ToList());
    }

    /// <summary>Moves the order to another time of the same length and calculates the program again.</summary>
    public async Task<CommandResult> MoveAsync(int id, DateTime from)
    {
        var moved = await ChangeAsync(id, async (db, order, user) =>
        {
            if (CannotPlan(order) is { } reason) return new(false, reason);
            if (await LockedAsync(db, id) is { } locked) return new(false, locked);
            if (from <= engine.Snapshot.Time) return new(false, L("Taj termin je već prošao."));
            (order.PlannedFrom, order.PlannedTo) = (from, from + (order.PlannedTo - order.PlannedFrom));
            return Complete(order, user, L($"Izabran termin {Labels.Time(from)}"), L("Termin je promenjen"), journal: false);
        });
        if (!moved.Ok) return moved;
        return await CalculateAsync(id) is { Ok: false } failed ? failed : new(true, L("Termin je promenjen i program je ponovo izračunat"));
    }

    // ---- approval ----------------------------------------------------------------------------

    private static Task<WorkPlanRow?> PlanOfAsync(DmsDb db, int order) => db.WorkPlans.FirstOrDefaultAsync(p => p.OrderId == order);

    /// <summary>Why the place and the time of the order must stay as they are.</summary>
    private static async Task<string?> LockedAsync(DmsDb db, int order) =>
        await PlanOfAsync(db, order) is { Status: WorkPlanStatus.Submitted or WorkPlanStatus.Approved or WorkPlanStatus.Active } plan
            ? L($"Isključenje za ovaj nalog je u stanju: {plan.Status.Text().ToLowerInvariant()}. Mesto i vreme radova mogu da se menjaju tek kada se povuče.") : null;

    /// <param name="version">What the user was looking at.</param>
    public Task<CommandResult> SubmitPlanAsync(int id, int version) => ChangeAsync(id, async (db, order, user) =>
    {
        if (CannotPlan(order) is { } reason) return new(false, reason);
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Draft } plan) return new(false, L("Nema pripremljenog isključenja."));
        if (new PlannedOutage(order, plan).IsStale) return new(false, L("Mesto ili vreme radova je promenjeno. Ponovo izračunaj program."));
        if (order.PlannedFrom <= engine.Snapshot.Time) return new(false, L("Početak radova je već prošao. Izaberi drugi termin."));
        (plan.Status, plan.SubmittedBy, plan.ApprovedBy, plan.Comment) = (WorkPlanStatus.Submitted, user, "", "");
        return Complete(order, user, L("Isključenje poslato na odobravanje"), L("Isključenje je poslato na odobravanje"));
    }, version: version);

    /// <summary>The program is calculated once more, because other works may have been approved in the meantime.</summary>
    public Task<CommandResult> ApprovePlanAsync(int id, int version) => ChangeAsync(id, async (db, order, user) =>
    {
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Submitted } plan) return new(false, L("Isključenje ne čeka odobrenje."));
        if (plan.SubmittedBy == user) return new(false, L("Isključenje mora da odobri neko drugi, a ne onaj ko ga je poslao."));
        if (CannotPlan(order) is { } reason) return new(false, reason);
        if (order.PlannedFrom <= engine.Snapshot.Time) return new(false, L("Početak radova je već prošao. Vrati isključenje na doradu."));
        var (from, to) = (order.PlannedFrom!.Value, order.PlannedTo!.Value);
        var others = await OthersAsync(db, order.Scope, id, from, to);
        var (program, problem) = await Task.Run(() => Calculate(order.Element, from, to, others));
        if (program is null || !program.SameAs(plan.Program!))
        {
            // Kept, so that the author sees at once what is different.
            (plan.Status, plan.Comment) = (WorkPlanStatus.Draft, problem ?? L("Program se promenio od slanja, zbog drugih radova ili nove verzije mreže. Pregledaj ga i pošalji ponovo."));
            if (program is not null) plan.Keep(program);
            return Complete(order, user, L($"Isključenje nije odobreno: {plan.Comment}"), L($"Nije odobreno. {plan.Comment}"));
        }
        plan.Keep(program);
        (plan.Status, plan.ApprovedBy) = (WorkPlanStatus.Approved, user);
        if (program.CustomersDark + program.CustomersBrief == 0) return Complete(order, user, L("Isključenje odobreno"), L("Isključenje je odobreno"));
        var notice = await NoticeHoursAsync(db);
        return Complete(order, user, L("Isključenje odobreno"), from - engine.Snapshot.Time < TimeSpan.FromHours(notice)
            ? L($"Isključenje je odobreno. Do početka ima manje od {notice} h, pa odmah obavesti potrošače.") : L("Isključenje je odobreno. Obavesti potrošače."));
    }, version: version);

    public Task<CommandResult> ReturnPlanAsync(int id, string comment) => ChangeAsync(id, async (db, order, user) =>
    {
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Submitted } plan) return new(false, L("Isključenje ne čeka odobrenje."));
        if (string.IsNullOrWhiteSpace(comment)) return new(false, L("Upiši šta treba da se promeni."));
        var text = OutageDesk.Clip(comment, 500);
        (plan.Status, plan.Comment) = (WorkPlanStatus.Draft, $"{user}: {text}");
        return Complete(order, user, L($"Isključenje vraćeno na doradu: {text}"), L("Isključenje je vraćeno na doradu"));
    });

    /// <summary>Back to a draft, so that the place or the time can change.</summary>
    public Task<CommandResult> WithdrawPlanAsync(int id, string reason) => ChangeAsync(id, async (db, order, user) =>
    {
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Submitted or WorkPlanStatus.Approved or WorkPlanStatus.Active } plan) return new(false, L("Isključenje nije poslato."));
        if (plan.Status == WorkPlanStatus.Active)
        {
            // Nothing has been switched for it yet, or everything is back.
            if (order.Status == OrderStatus.Working) return new(false, L("Radovi su u toku. Prvo ih prekini."));
            if (Banned(id).Count > 0) return new(false, L("Prvo ukini zabrane na aparatima."));
            if (engine.Snapshot.Plans.Any(p => p.Status == PlanStatus.Executing && p.Work?.Order == id)) return new(false, L("Isključenje se izvršava. Sačekaj kraj ili ga prekini."));
            if (LeftOut(plan).Count > 0) return new(false, L("Mreža još nije vraćena u osnovno stanje posle ovog isključenja."));
        }
        if (string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši zašto se isključenje povlači."));
        var (text, told) = (OutageDesk.Clip(reason, 500), plan.NoticeAt is not null);
        (plan.Status, plan.ApprovedBy, plan.NoticeAt, plan.NoticeBy, plan.StartedAt, plan.Comment) = (WorkPlanStatus.Draft, "", null, "", null, $"{user}: {text}");
        return Complete(order, user, L($"Isključenje povučeno: {text}"),
            told ? L("Isključenje je povučeno. Potrošači su već obavešteni, pa im javi izmenu.") : L("Isključenje je povučeno"));
    });

    public Task<CommandResult> NoticePlanAsync(int id) => ChangeAsync(id, async (db, order, user) =>
    {
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Approved or WorkPlanStatus.Active } plan) return new(false, L("Potrošači se obaveštavaju tek kada je isključenje odobreno."));
        if (plan.NoticeAt is not null) return new(false, L("Već je upisano da su potrošači obavešteni."));
        (plan.NoticeAt, plan.NoticeBy) = (engine.Snapshot.Time, user);
        return Complete(order, user, L("Potrošači obavešteni o isključenju"), L("Upisano je da su potrošači obavešteni"));
    });

    // ---- the day itself ----------------------------------------------------------------------

    /// <summary>What the dispatcher has to explain before the switching is proposed, or null.</summary>
    private string? NeedsReason(OrderRow order, WorkPlanRow plan, WorkProgram now)
    {
        var expected = plan.Program!.Dark.Select(s => s.Id).ToHashSet();
        var reasons = new List<string>();
        if (now.Dark.Where(s => !expected.Contains(s.Id)).ToList() is { Count: > 0 } more)
            reasons.Add(L($"Bez napona bi ostalo i ono što nije najavljeno: {string.Join(", ", more.Take(8).Select(s => s.Id))}{(more.Count > 8 ? L($" i još {more.Count - 8}") : "")} ({more.Sum(s => s.Customers):N0} potrošača)."));
        if (plan.NoticeAt is null && now.CustomersDark > 0) reasons.Add(L("Nije upisano da su potrošači obavešteni."));
        if (order.PlannedFrom - engine.Snapshot.Time > EarlyStart) reasons.Add(L($"Početak je najavljen za {Labels.Time(order.PlannedFrom)}."));
        return reasons.Count == 0 ? null : string.Join(" ", reasons);
    }

    /// <summary>Calculates the switching from the present state and proposes it. The dispatcher approves it as any other plan.</summary>
    /// <param name="reason">Needed only when the customers are worse off than it was announced to them.</param>
    public Task<CommandResult> PreparePlanAsync(int id, string reason) => ChangeAsync(id, async (db, order, user) =>
    {
        if (CannotPlan(order) is { } closed) return new(false, closed);
        if (await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Approved or WorkPlanStatus.Active } plan) return new(false, L("Isključenje nije odobreno."));
        if (order.Status == OrderStatus.Working) return new(false, L("Ekipa već radi."));
        if (order.PlannedTo <= engine.Snapshot.Time) return new(false, L("Najavljeno vreme je prošlo. Povuci isključenje i izaberi drugi termin."));
        var given = OutageDesk.Clip(reason, 500);
        string? problem = null;
        WorkProgram? program = null;
        var place = new WorkPlace(order.Element, id, L($"Nalog {id}: {order.Title}"), order.PlannedTo!.Value);
        var result = engine.RequestIsolation(GridElement.Find(engine.Model, order.Element)!, place, now =>
        {
            (program, problem) = (now, NeedsReason(order, plan, now));
            return problem is not null && given == "" ? L($"{problem} Ako ipak isključuješ, upiši razlog.") : null;
        }, user);
        var separated = result.Message == GridEngine.AlreadySeparated;
        if (!result.Ok && !separated) return result;
        (plan.Status, plan.StartedAt) = (WorkPlanStatus.Active, plan.StartedAt ?? engine.Snapshot.Time);
        // The present state may ask for other switches than those that were approved.
        if (program is not null) plan.Switches = [.. plan.Switches.Union(WorkPlanRow.SwitchesOf(program))];
        return Complete(order, user, (separated ? L("Mesto rada je već odvojeno") : L("Pripremljeno isključenje")) + (problem is null ? "" : L($". {problem} Razlog: {given}")),
            separated ? L("Mesto rada je već odvojeno od mreže. Postavi zabrane.") : result.Message, journal: problem is not null);
    }, onDuty: true);

    /// <summary>The work takes longer than it was announced.</summary>
    /// <param name="accept">The dispatcher knows that the limits will be exceeded.</param>
    public Task<CommandResult> ExtendPlanAsync(int id, DateTime until, bool accept) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive || await PlanOfAsync(db, id) is not { Status: WorkPlanStatus.Active }) return new(false, L("Isključenje nije u toku."));
        if (until <= engine.Snapshot.Time || until <= order.PlannedTo) return new(false, L("Novi kraj mora da bude posle sadašnjeg i u budućnosti."));
        var result = engine.ExtendWork(id, until, accept, user);
        if (!result.Ok) return result;
        order.PlannedTo = until;
        return Complete(order, user, L($"Radovi produženi do {Labels.Time(until)}"), L($"{result.Message} Javi potrošačima novi kraj."), journal: false);
    }, onDuty: true);

    /// <summary>Switches of the program that are not in their normal position now.</summary>
    public IReadOnlyList<Switch> LeftOut(WorkPlanRow plan)
    {
        var names = plan.Switches.ToHashSet();
        return [.. engine.Model.Switches.Where(s => names.Contains(s.Id) && engine.Snapshot.Closed[s.Index] != s.NormallyClosed)];
    }

    private static async Task ClosePlanAsync(DmsDb db, OrderRow order, DateTime now)
    {
        if (await PlanOfAsync(db, order.Id) is not { Status: not (WorkPlanStatus.Completed or WorkPlanStatus.Cancelled) } plan) return;
        (plan.Status, plan.FinishedAt) = (plan.Status == WorkPlanStatus.Active ? WorkPlanStatus.Completed : WorkPlanStatus.Cancelled, now);
    }
}
