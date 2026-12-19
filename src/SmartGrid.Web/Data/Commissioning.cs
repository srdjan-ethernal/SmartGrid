using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Whether the equipment is brought under control step by step.</summary>
public enum RolloutPolicy
{
    /// <summary>Only for the real equipment.</summary>
    Equipment,
    /// <summary>Also in the trial with the equipment simulator, for training.</summary>
    Always,
    /// <summary>Never, for example when an existing SCADA has already tested every signal.</summary>
    Off,
}

public enum CommissioningKind { Test, Revoked }

/// <summary>A test of a command with a crew on site, or a switch sent back to testing.</summary>
public sealed class CommissioningRow
{
    public int Id { get; set; }
    public OperatingMode Mode { get; set; }
    public CommissioningKind Kind { get; set; }
    public string Switch { get; set; } = "";
    public bool Close { get; set; }
    /// <summary>See <see cref="FieldMap.Wiring"/>. A test holds only while it stays the same.</summary>
    public string Wiring { get; set; } = "";
    public bool Passed { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    public string Crew { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>The distribution company has accepted the region. Then FLISR may also run by itself.</summary>
public sealed class AcceptanceRow
{
    public int Id { get; set; }
    public OperatingMode Mode { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    /// <summary>Where it is recorded, for example the number of the minutes.</summary>
    public string Document { get; set; } = "";
    public int TrialRunId { get; set; }
    public int Commissioned { get; set; }
    public DateTime? WithdrawnAt { get; set; }
    public string WithdrawnBy { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <param name="Open">The last passed test of opening, null when there is none that holds.</param>
public sealed record SwitchCommissioning(int Switch, string Id, string Station, string Wiring, CommissioningRow? Open, CommissioningRow? Close,
    CommissioningRow? LastFailure)
{
    public bool Commissioned => Open is not null && Close is not null;
}

/// <summary>Where the region stands, for the centre.</summary>
public sealed record RolloutSummary(bool ReadOnly, bool TrialRunning, bool? TrialMet, int Commissioned, int Commandable, DateTime? AcceptedAt);

public sealed record RolloutView(bool Gated, OperatingMode Mode, TrialRunRow? Trial, TrialRunRow? Running, string? ControlRefusal,
    IReadOnlyList<SwitchCommissioning> Switches, AcceptanceRow? Acceptance, IReadOnlyList<AcceptanceRow> Withdrawn)
{
    public int Commissioned => Switches.Count(s => s.Commissioned);
}

/// <summary>
/// Bringing the equipment under control: first a trial run whose condition was met, then each switch tested with
/// a crew on site, at last the acceptance of the region.
/// </summary>
public static class RolloutRules
{
    public static string NoTrial => L("Upravljanje opremom se uključuje tek posle probnog rada u kome je ispunjen dogovoreni uslov. Probni rad se vodi na strani Probni rad.");
    public static string NoAcceptance => L("Automatski FLISR se uključuje tek posle prijema oblasti, na strani Puštanje u rad.");

    public static TrialRunRow? LastTrial(DmsDb db, OperatingMode mode) =>
        db.TrialRuns.AsNoTracking().Where(r => r.Mode == mode && r.EndedAt != null).OrderByDescending(r => r.Id).FirstOrDefault();

    public static string? ControlRefusal(TrialRunRow? trial) => trial switch
    {
        null => NoTrial,
        { Met: false } => L($"Poslednji probni rad ({ShowDay(trial.StartedAt.ToLocalTime())} do {ShowDay(trial.EndedAt!.Value.ToLocalTime())}) nije ispunio uslov. Upravljanje opremom se uključuje tek posle probnog rada u kome je uslov ispunjen."),
        _ => null,
    };

    public static AcceptanceRow? Acceptance(DmsDb db, OperatingMode mode) =>
        db.Acceptances.AsNoTracking().Where(a => a.Mode == mode && a.WithdrawnAt == null).OrderByDescending(a => a.Id).FirstOrDefault();

    /// <summary>
    /// Every switch that has a command, with the tests that hold for it. A test holds while the wiring is the same,
    /// and until the switch was sent back to testing or failed a test in the same direction.
    /// </summary>
    public static List<SwitchCommissioning> Switches(FieldMap map, IEnumerable<CommissioningRow> rows)
    {
        var model = map.Model;
        var bySwitch = rows.OrderBy(r => r.Id).GroupBy(r => r.Switch, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var result = new List<SwitchCommissioning>(map.Commands.Count);
        foreach (var sw in map.Commands.Keys.Order())
        {
            var id = model.SwitchId(sw);
            var wiring = map.Wiring(sw);
            CommissioningRow? open = null, close = null, failure = null;
            foreach (var row in bySwitch.GetValueOrDefault(id) ?? [])
            {
                if (row.Kind == CommissioningKind.Revoked) (open, close) = (null, null);
                else if (!row.Passed)
                {
                    failure = row;
                    if (row.Close) close = null;
                    else open = null;
                }
                else if (row.Wiring == wiring)
                {
                    if (row.Close) close = row;
                    else open = row;
                }
            }
            result.Add(new(sw, id, model.SwitchPlace(sw), wiring, open, close, failure));
        }
        return result;
    }

    /// <summary>What the engine may do with the equipment now. Null when there is no step-by-step rollout.</summary>
    public static Rollout? Read(DmsDb db, GridWorld world)
    {
        if (world.Map is not { Setup.Gated: true } map) return null;
        var mode = world.Mode;
        var commissioned = new bool[map.Model.SwitchCount];
        var rows = db.Commissioning.AsNoTracking().Where(r => r.Mode == mode).ToList();
        foreach (var s in Switches(map, rows).Where(s => s.Commissioned)) commissioned[s.Switch] = true;
        return new Rollout(ControlRefusal(LastTrial(db, mode)), commissioned, Acceptance(db, mode) is null ? NoAcceptance : null);
    }

    public static async Task<RolloutSummary?> SummaryAsync(DmsDb db, GridWorld world, CancellationToken cancel)
    {
        if (world.Map is not { } map) return null;
        var mode = world.Mode;
        var live = world.Engine.Snapshot.Live;
        var running = await db.TrialRuns.AsNoTracking().AnyAsync(r => r.Mode == mode && r.EndedAt == null, cancel);
        var last = await db.TrialRuns.AsNoTracking().Where(r => r.Mode == mode && r.EndedAt != null).OrderByDescending(r => r.Id).FirstOrDefaultAsync(cancel);
        var accepted = await db.Acceptances.AsNoTracking().Where(a => a.Mode == mode && a.WithdrawnAt == null).OrderByDescending(a => a.Id)
            .Select(a => (DateTime?)a.At).FirstOrDefaultAsync(cancel);
        var commissioned = live?.Rollout?.Commissioned is { } flags ? map.Commands.Keys.Count(sw => flags[sw]) : map.Commands.Count;
        return new(map.Setup.ReadOnly, running, last?.Met, commissioned, map.Commands.Count, accepted);
    }
}

/// <summary>Tests of commands with a crew on site, and the acceptance of the region.</summary>
public sealed class CommissioningDesk(AccessGuard guard, GridHost host, GridStore store, IDbContextFactory<DmsDb> factory)
{
    public const string Source = "Puštanje u rad";

    public async Task<RolloutView> ViewAsync()
    {
        var world = host.World;
        var mode = world.Mode;
        await using var db = await factory.CreateDbContextAsync();
        var running = await db.TrialRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Mode == mode && r.EndedAt == null);
        if (world.Map is not { Setup.Gated: true } map) return new(false, mode, null, running, null, [], null, []);
        var trial = RolloutRules.LastTrial(db, mode);
        var rows = await db.Commissioning.AsNoTracking().Where(r => r.Mode == mode).ToListAsync();
        var acceptances = await db.Acceptances.AsNoTracking().Where(a => a.Mode == mode).OrderByDescending(a => a.Id).ToListAsync();
        return new(true, mode, trial, running, RolloutRules.ControlRefusal(trial), RolloutRules.Switches(map, rows),
            acceptances.FirstOrDefault(a => a.WithdrawnAt is null), [.. acceptances.Where(a => a.WithdrawnAt is not null)]);
    }

    /// <summary>Sends a test command. The outcome is recorded afterwards, with what the crew has seen.</summary>
    public async Task<CommandResult> TestAsync(int sw, bool close, string crew)
    {
        if (host.World.Map is not { Setup.Gated: true }) return new(false, L("Na ovom serveru se aparati ne puštaju u rad ispitivanjem."));
        var (user, refusal) = await guard.OperatorAsync();
        return user is null ? new(false, refusal!) : host.Current.TestCommand(sw, close, user.UserName!, crew);
    }

    /// <summary>
    /// Records the test that has been answered. It passes only when the equipment has reported the new position
    /// and the crew has seen the switch move.
    /// </summary>
    public async Task<CommandResult> RecordAsync(int sw, bool crewSawIt, string note)
    {
        var (user, refusal) = await guard.OperatorAsync();
        if (user is null) return new(false, refusal!);
        var world = host.World;
        if (world.Map is not { Setup.Gated: true } map) return new(false, L("Na ovom serveru se aparati ne puštaju u rad ispitivanjem."));
        var engine = world.Engine;
        if (engine.Snapshot.Live?.Tests.GetValueOrDefault(sw) is not { } test) return new(false, L("Za ovaj aparat nema ispitivanja koje čeka zapis."));
        if (test.Outcome == CommissioningOutcome.Sent) return new(false, L("Oprema još nije odgovorila na ispitnu komandu."));
        var passed = crewSawIt && test.Outcome == CommissioningOutcome.Confirmed;
        if (!crewSawIt && string.IsNullOrWhiteSpace(note)) return new(false, L("Upiši šta je ekipa videla."));
        var id = engine.Model.SwitchId(sw);
        var text = test.Outcome == CommissioningOutcome.Failed ? L($"oprema: {test.Reason}") : crewSawIt ? "" : L("ekipa nije videla da se aparat pomerio");
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Commissioning.Add(new CommissioningRow
            {
                Mode = world.Mode, Kind = CommissioningKind.Test, Switch = id, Close = test.Close, Wiring = map.Wiring(sw), Passed = passed,
                At = DateTime.UtcNow, By = user.UserName!, Crew = test.Crew,
                Note = string.Join(". ", new[] { text, note.Trim() }.Where(t => t != "")),
            });
            await db.SaveChangesAsync();
        }
        engine.ForgetTest(sw);
        var direction = test.Close ? L("uključivanje") : L("isključivanje");
        host.Audit(user.UserName!, L($"Ispitivanje {id}, {direction}: {(passed ? L("uspelo") : L("nije uspelo"))}, ekipa {test.Crew}"));
        var now = Apply(world);
        if (!passed) return new(false, L($"Zapisano: {direction} {id} nije uspelo."));
        return new(true, now?.Commissioned[sw] == true ? L($"{id} je pušten u rad. Sistem mu od sada šalje komande.") : L($"Zapisano: {direction} {id} je uspelo."));
    }

    /// <summary>The switch is operated by crews again until it is tested anew, for example after work on it.</summary>
    public async Task<CommandResult> RevokeAsync(int sw, string reason)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Aparat vraća u ispitivanje administrator."));
        if (string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši zašto se aparat ponovo ispituje."));
        var world = host.World;
        if (world.Map is not { Setup.Gated: true } map || !map.Commands.ContainsKey(sw)) return new(false, L("Aparat nema komandu."));
        var id = map.Model.SwitchId(sw);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Commissioning.Add(new CommissioningRow
            {
                Mode = world.Mode, Kind = CommissioningKind.Revoked, Switch = id, Wiring = map.Wiring(sw), At = DateTime.UtcNow, By = admin.UserName!,
                Note = reason.Trim(),
            });
            await db.SaveChangesAsync();
        }
        host.Audit(admin.UserName!, L($"{id} vraćen u ispitivanje: {reason.Trim()}"));
        Apply(world);
        return new(true, L($"{id} se ponovo ispituje. Do tada ga rukuju ekipe."));
    }

    public async Task<CommandResult> AcceptAsync(string document)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Prijem upisuje administrator."));
        if (string.IsNullOrWhiteSpace(document)) return new(false, L("Upiši zapisnik o prijemu."));
        var view = await ViewAsync();
        if (!view.Gated) return new(false, L("Na ovom serveru se prijem ne vodi."));
        if (view.ControlRefusal is { } refusal) return new(false, refusal);
        if (view.Acceptance is not null) return new(false, L("Oblast je već primljena."));
        var missing = view.Switches.Where(s => !s.Commissioned).ToList();
        if (missing.Count > 0)
            return new(false, L($"Nisu pušteni u rad svi aparati sa komandom: još {missing.Count} ({string.Join(", ", missing.Take(5).Select(s => s.Id))}{(missing.Count > 5 ? ", …" : "")})."));
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Acceptances.Add(new AcceptanceRow
            {
                Mode = view.Mode, At = DateTime.UtcNow, By = admin.UserName!, Document = document.Trim(), TrialRunId = view.Trial!.Id,
                Commissioned = view.Commissioned,
            });
            await db.SaveChangesAsync();
        }
        host.Audit(admin.UserName!, L($"Prijem oblasti: {document.Trim()}, pušteno u rad {view.Commissioned} aparata"));
        Apply(host.World);
        return new(true, L("Prijem je upisan. Automatski FLISR sada može da se uključi."));
    }

    public async Task<CommandResult> WithdrawAsync(string reason)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Prijem poništava administrator."));
        if (string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši zašto se prijem poništava."));
        var mode = host.World.Mode;
        await using (var db = await factory.CreateDbContextAsync())
        {
            if (await db.Acceptances.Where(a => a.Mode == mode && a.WithdrawnAt == null).OrderByDescending(a => a.Id).FirstOrDefaultAsync() is not { } row)
                return new(false, L("Oblast nije primljena."));
            (row.WithdrawnAt, row.WithdrawnBy, row.Reason) = (DateTime.UtcNow, admin.UserName!, reason.Trim());
            await db.SaveChangesAsync();
        }
        host.Audit(admin.UserName!, L($"Poništen prijem oblasti: {reason.Trim()}"));
        Apply(host.World);
        return new(true, L("Prijem je poništen. FLISR radi samo kao savetodavni."));
    }

    private Rollout? Apply(GridWorld world)
    {
        store.ApplyRollout(world);
        return world.Engine.Snapshot.Live?.Rollout;
    }

    /// <summary>For anyone signed in. The endpoint that serves it checks the sign-in.</summary>
    public async Task<byte[]?> ReportAsync()
    {
        var view = await ViewAsync();
        if (!view.Gated) return null;
        await using var db = await factory.CreateDbContextAsync();
        var mode = view.Mode;
        var tests = await db.Commissioning.AsNoTracking().Where(r => r.Mode == mode).OrderBy(r => r.Id).ToListAsync();
        static DateTime Local(DateTime utc) => utc.ToLocalTime();
        static object? When(CommissioningRow? row) => row is null ? null : Local(row.At);
        var a = view.Acceptance;
        return ExcelTables.Export(
            new ExcelSheet("Pregled", ["Stavka", "Vrednost"], new object?[][]
            {
                [L("Režim"), ScadaAdministration.Name(mode)],
                [L("Probni rad"), view.Trial is { } t ? L($"{ShowDay(Local(t.StartedAt))} do {ShowDay(Local(t.EndedAt!.Value))}, {t.Days} dana: {t.Outcome}") : L("nije završen")],
                [L("Uslov probnog rada ispunjen"), view.Trial?.Met == true ? L("Da") : L("Ne")],
                [L("Aparata sa komandom"), view.Switches.Count],
                [L("Pušteno u rad"), view.Commissioned],
                [L("Prijem"), a is null ? L("nije upisan") : $"{ShowDayTime(Local(a.At))}, {a.By}: {a.Document}"],
                [L("Izveštaj napravljen"), DateTime.Now],
            }),
            new ExcelSheet("Aparati", ["Aparat", "Stanica", "Ožičenje", "Isključivanje ispitano", "Ekipa", "Uključivanje ispitano", "Ekipa", "Pušten u rad", "Poslednji neuspeh"],
                view.Switches.Select(s => new object?[]
                {
                    s.Id, s.Station, s.Wiring, When(s.Open), s.Open?.Crew, When(s.Close), s.Close?.Crew, s.Commissioned ? L("Da") : L("Ne"),
                    s.LastFailure is { } f ? $"{ShowDayTime(Local(f.At))}: {f.Note}" : null,
                })),
            new ExcelSheet("Ispitivanja", ["Vreme", "Aparat", "Vrsta", "Smer", "Uspelo", "Ekipa", "Zapisao", "Ožičenje", "Napomena"],
                tests.Select(r => new object?[]
                {
                    Local(r.At), r.Switch, r.Kind == CommissioningKind.Test ? L("Ispitivanje") : L("Vraćen u ispitivanje"),
                    r.Kind == CommissioningKind.Test ? r.Close ? L("uključivanje") : L("isključivanje") : null,
                    r.Kind == CommissioningKind.Test ? r.Passed ? L("Da") : L("Ne") : null, r.Crew, r.By, r.Wiring, r.Note,
                })));
    }
}
