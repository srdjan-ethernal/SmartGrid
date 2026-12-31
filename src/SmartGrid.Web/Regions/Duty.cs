using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Regions;

/// <param name="Required">Only those on duty may give commands.</param>
/// <param name="Offer">A handover that nobody has accepted yet.</param>
public sealed record DutyState(bool Required, IReadOnlyList<DutyRow> OnDuty, HandoverRow? Offer)
{
    public bool IsOnDuty(string? userName) => OnDuty.Any(d => d.UserName == userName);
}

/// <summary>Who is on duty now. Kept in memory because every command asks.</summary>
public sealed class DutyRoster(IDbContextFactory<DmsDb> factory)
{
    private volatile DutyState? _state;

    public event Action? Changed;

    public DutyState State => _state ??= Read();

    /// <summary>Held while the roster is being changed.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void Refresh()
    {
        _state = Read();
        Changed?.Invoke();
    }

    /// <summary>Why this user may not give commands now, null when they may.</summary>
    public string? Refusal(string userName) => State is { Required: true } state && !state.IsOnDuty(userName)
        ? L("Nisi u smeni. Komande daje samo dispečer koji je preuzeo smenu.") : null;

    private DutyState Read()
    {
        using var db = factory.CreateDbContext();
        return new(db.Settings.Any(s => s.Key == SettingRow.DutyRequired),
            db.Duties.AsNoTracking().Where(d => d.To == null).OrderBy(d => d.Id).ToList(),
            db.Handovers.AsNoTracking().Where(h => h.AcceptedAt == null && h.WithdrawnAt == null).OrderByDescending(h => h.Id).FirstOrDefault());
    }
}

/// <summary>One group of things that the next dispatcher has to know.</summary>
/// <param name="Count">Of all of them, also when there are too many to list.</param>
public sealed record HandoverSection(string Title, int Count, IReadOnlyList<string> Lines)
{
    private const int Most = 50;

    private static HandoverSection Of(string title, IEnumerable<string> lines)
    {
        var all = lines.ToList();
        return new(title, all.Count, [.. all.Take(Most)]);
    }

    /// <summary>Only what differs from an ordinary quiet network.</summary>
    public static IReadOnlyList<HandoverSection> Describe(GridModel model, GridSnapshot s, IEnumerable<OrderRow> working, IEnumerable<PlannedOutage>? planned = null)
    {
        string Switch(int sw) => model.SwitchId(sw);
        var switches = Enumerable.Range(0, s.AllClosed.Length).ToList();
        var above = model.Supply?.Switches ?? [];
        return
        [
            Of(L("Aktivni kvarovi"), s.Faults.Select(f => f.Located
                ? L($"{model.Branches[f.Branch].Id}, od {ShowShortTime(f.OccurredAt)}")
                : L($"Zona iza {Switch(f.TrippedBreaker)}, mesto nije nađeno, od {ShowShortTime(f.OccurredAt)}"))),
            Of(L("Prekidi u toku"), s.Outages.Where(o => o.EndedAt is null).Select(o =>
                L($"{o.Device}, od {ShowShortTime(o.StartedAt)}, bez napona {o.Stations.Where(x => x.To is null).Sum(x => x.Customers):N0} potrošača"))),
            Of(L("Planovi koji čekaju ili se izvršavaju"), s.Plans.Where(p => p.IsActive).Select(p =>
                L($"{p.Place}: {(p.Status == PlanStatus.Executing ? L("izvršava se") : L("čeka odobrenje"))}, {p.Steps.Count(x => x.Status == StepStatus.Done)} od {p.Steps.Count} koraka"))),
            Of(L("Komande bez potvrde"), (s.Live?.Pending ?? []).Select(c => L($"{(c.Close ? L("Uključi") : L("Isključi"))} {Switch(c.Switch)}, poslato u {c.SentAt:HH:mm:ss}"))),
            Of(L("Manipulacije ekipa"), s.CrewJobs.Select(j => L($"{(j.Close ? L("Uključi") : L("Isključi"))} {Switch(j.Switch)}, traži {j.RequestedBy}"))),
            Of(L("Nalozi u radu"), working.Select(o => L($"Nalog {o.Id}: {o.Title}{(o.Crew is { } crew ? $", {crew.Name}" : "")}"))),
            Of(L("Planirani radovi danas i sutra"), (planned ?? []).Select(p => L($"Nalog {p.Order.Id}: {p.Order.Element}, od {ShowShortTime(p.Order.PlannedFrom)} do {ShowShortTime(p.Order.PlannedTo)}, {p.Status.Text().ToLowerInvariant()}{(p.NeedsNotice ? L(", potrošači nisu obavešteni") : "")}"))),
            Of(L("Zabrane manipulacije"), switches.Where(sw => s.Tag(sw) is not null).Select(sw => $"{Switch(sw)}: {s.Tag(sw)}")),
            Of(L("Aparati van osnovnog stanja"), model.Switches.Where(x => s.Closed[x.Index] != x.NormallyClosed).Select(x => $"{x.Id} {(s.Closed[x.Index] ? L("uključen") : L("isključen"))}")
                .Concat(above.Where(x => s.Supply is { } v && v.Closed[x.Index] != x.NormallyClosed).Select(x => $"{x.Id} {(s.Supply!.Closed[x.Index] ? L("uključen") : L("isključen"))}"))),
            Of(L("Nepotvrđeni alarmi"), s.Alarms.Where(a => !a.Acknowledged).Select(a => $"{ShowShortTime(a.RaisedAt)} {a.Text}")),
            Of(L("Ručna regulacija napona"), model.Substations.Where(x => s.TapManual[x.Index]).Select(x => x.Name)),
        ];
    }
}

/// <summary>Taking over and handing over the watch.</summary>
public sealed class DutyDesk(AccessGuard guard, DutyRoster roster, GridHost host, IDbContextFactory<DmsDb> factory)
{
    private static CommandResult Denied => new(false, L("Nemaš pravo na ovu radnju ili je prijava istekla"));

    public async Task<IReadOnlyList<HandoverSection>> DescribeAsync()
    {
        var engine = host.Current;
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var working = await db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope && o.Status == OrderStatus.Working).OrderBy(o => o.Id).ToListAsync();
        var (now, limit) = (engine.Snapshot.Time, engine.Snapshot.Time.Date.AddDays(2));
        var planned = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.NeedsIsolation && o.PlannedFrom < limit && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Join(db.WorkPlans.Where(p => p.Status != WorkPlanStatus.Completed && p.Status != WorkPlanStatus.Cancelled), o => o.Id, p => p.OrderId, (o, p) => new { Order = o, Plan = p })
            .OrderBy(x => x.Order.PlannedFrom).ToListAsync();
        return HandoverSection.Describe(engine.Model, engine.Snapshot, working,
            planned.Where(x => x.Order.PlannedTo >= now || x.Plan.Status == WorkPlanStatus.Active).Select(x => new PlannedOutage(x.Order, x.Plan)));
    }

    public async Task<IReadOnlyList<HandoverRow>> HistoryAsync(int count)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Handovers.AsNoTracking().Where(h => h.AcceptedAt != null).OrderByDescending(h => h.Id).Take(count).ToListAsync();
    }

    public Task<CommandResult> RequireAsync(bool required) => ChangeAsync([Roles.Administrator], async (db, user) =>
    {
        var row = await db.Settings.FindAsync(SettingRow.DutyRequired);
        if (required == row is not null) return new(true, L("Pravilo je isto"));
        if (required) db.Settings.Add(new() { Key = SettingRow.DutyRequired, Value = "1" });
        else db.Settings.Remove(row!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, required ? L("Uvedeno pravilo: komande daje samo dispečer u smeni") : L("Ukinuto pravilo: komande mogu da daju svi dispečeri"));
        return new(true, required ? L("Od sada komande daje samo dispečer u smeni") : L("Komande mogu da daju svi dispečeri"));
    });

    /// <summary>Begins a duty when nobody has one, or joins those who do.</summary>
    public Task<CommandResult> StartAsync() => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        var state = roster.State;
        if (state.IsOnDuty(user.UserName)) return new(false, L("Već si u smeni."));
        if (state.Offer is not null) return new(false, L("Smena je ponuđena za predaju. Pročitaj predaju i preuzmi je."));
        db.Duties.Add(Begin(user));
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, state.OnDuty.Count == 0 ? L("Početak smene") : L("Pridruživanje smeni"));
        return new(true, state.OnDuty.Count == 0 ? L("Preuzeta je smena") : L("U smeni si"));
    });

    /// <summary>The outgoing dispatcher stays responsible until somebody accepts.</summary>
    /// <param name="draft">What the system proposed, when the note began from it.</param>
    public Task<CommandResult> OfferAsync(string note, string draft = "") => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        var state = roster.State;
        if (!state.IsOnDuty(user.UserName)) return new(false, L("Nisi u smeni."));
        if (state.Offer is not null) return new(false, L("Jedna predaja već čeka preuzimanje."));
        if (string.IsNullOrWhiteSpace(note)) return new(false, L("Upiši napomenu za sledeću smenu, makar da posebnih napomena nema."));
        db.Handovers.Add(new() { FromUser = user.UserName!, WrittenAt = GridStore.Now, Note = OutageDesk.Clip(note, 4000), Draft = OutageDesk.Clip(draft, HandoverWriter.MaxLength), Scope = host.Current.Scope });
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L("Smena ponuđena za predaju"));
        return new(true, L("Predaja čeka sledećeg dispečera. Do tada si i dalje u smeni."));
    });

    public Task<CommandResult> WithdrawAsync(int id) => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        if (await WaitingAsync(db, id) is not { } offer) return new(false, L("Ta predaja više ne čeka."));
        if (offer.FromUser != user.UserName) return new(false, L("Predaju može da povuče samo onaj ko ju je napisao."));
        offer.WithdrawnAt = GridStore.Now;
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L("Predaja smene povučena"));
        return new(true, L("Predaja je povučena. I dalje si u smeni."));
    });

    public Task<CommandResult> AcceptAsync(int id) => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        if (await WaitingAsync(db, id) is not { } offer) return new(false, L("Ta predaja više ne čeka."));
        if (offer.FromUser == user.UserName) return new(false, L("Smenu mora da preuzme drugi dispečer."));
        await CompleteAsync(offer, user);
        await RelieveAsync(db, offer.Id, d => d.UserName == offer.FromUser);
        if (!roster.State.IsOnDuty(user.UserName)) db.Duties.Add(Begin(user));
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Preuzeta smena od {offer.FromUser}"));
        return new(true, L("Preuzeta je smena"));
    });

    /// <summary>For the case that nobody can hand over, for instance in an illness.</summary>
    public Task<CommandResult> TakeWithoutHandoverAsync(string reason) => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        var others = roster.State.OnDuty.Where(d => d.UserName != user.UserName).ToList();
        if (others.Count == 0) return new(false, L("U smeni nema nikoga drugog."));
        if (string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši zašto preuzimaš bez predaje."));
        var names = string.Join(", ", others.Select(d => d.UserName));
        if (roster.State.Offer is { } waiting && await WaitingAsync(db, waiting.Id) is { } offer) offer.WithdrawnAt = GridStore.Now;
        var row = new HandoverRow { FromUser = names, WrittenAt = GridStore.Now, ForcedReason = OutageDesk.Clip(reason, 500) };
        await CompleteAsync(row, user);
        db.Handovers.Add(row);
        await db.SaveChangesAsync(); // gives it the number
        await RelieveAsync(db, row.Id, d => d.UserName != user.UserName);
        if (!roster.State.IsOnDuty(user.UserName)) db.Duties.Add(Begin(user));
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Preuzeta smena bez predaje. U smeni: {names}. Razlog: {row.ForcedReason}"));
        return new(true, L("Preuzeta je smena"));
    });

    /// <summary>Somebody who joined may leave while a colleague stays.</summary>
    public Task<CommandResult> LeaveAsync() => ChangeAsync(Roles.Operators, async (db, user) =>
    {
        var state = roster.State;
        if (!state.IsOnDuty(user.UserName)) return new(false, L("Nisi u smeni."));
        if (state.OnDuty.Count == 1) return new(false, L("U smeni nema nikoga drugog. Smenu moraš da predaš."));
        if (state.Offer?.FromUser == user.UserName) return new(false, L("Predaja još čeka. Povuci je ili sačekaj preuzimanje."));
        await RelieveAsync(db, null, d => d.UserName == user.UserName);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L("Izlazak iz smene, u smeni ostaje kolega"));
        return new(true, L("Više nisi u smeni"));
    });

    private static DutyRow Begin(DmsUser user) => new() { UserName = user.UserName!, DisplayName = user.DisplayName, From = GridStore.Now };

    private static Task<HandoverRow?> WaitingAsync(DmsDb db, int id) =>
        db.Handovers.FirstOrDefaultAsync(h => h.Id == id && h.AcceptedAt == null && h.WithdrawnAt == null);

    private async Task CompleteAsync(HandoverRow row, DmsUser user) =>
        (row.AcceptedAt, row.AcceptedBy, row.StateJson) = (GridStore.Now, user.UserName!, JsonSerializer.Serialize(await DescribeAsync()));

    private static async Task RelieveAsync(DmsDb db, int? handover, Func<DutyRow, bool> who)
    {
        foreach (var duty in (await db.Duties.Where(d => d.To == null).ToListAsync()).Where(who)) (duty.To, duty.HandoverId) = (GridStore.Now, handover);
    }

    private async Task<CommandResult> ChangeAsync(IReadOnlyCollection<string> roles, Func<DmsDb, DmsUser, Task<CommandResult>> change)
    {
        if (await guard.RequireAsync(roles) is not { } user) return Denied;
        await roster.Gate.WaitAsync();
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            var result = await change(db, user);
            if (result.Ok) roster.Refresh();
            return result;
        }
        finally
        {
            roster.Gate.Release();
        }
    }
}
