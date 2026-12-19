using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>A trial run beside the existing control system, agreed with the distribution company. At most one is open.</summary>
public sealed class TrialRunRow
{
    public int Id { get; set; }
    public OperatingMode Mode { get; set; }
    /// <summary>How many days in a row without a disagreement were agreed.</summary>
    public int Days { get; set; }
    /// <summary>Where it was agreed, for example the number of the minutes.</summary>
    public string Agreement { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public string StartedBy { get; set; } = "";
    public DateTime? EndedAt { get; set; }
    public string EndedBy { get; set; } = "";
    public string Outcome { get; set; } = "";
    /// <summary>The agreed condition was met when the run ended. Only then may the equipment be controlled.</summary>
    public bool Met { get; set; }
}

public enum FindingKind { Position, Model, Measurement }

/// <summary>Why the two systems disagreed, as found out by people.</summary>
public enum FindingCause { Unexplained, Model, Signals, Software, ExistingSystem, Field, ChangedMeanwhile }

/// <summary>A disagreement between this system and the existing one, or between positions and measurements.</summary>
public sealed class TrialFindingRow
{
    public int Id { get; set; }
    public int RunId { get; set; }
    public FindingKind Kind { get; set; }
    /// <summary>The same disagreement keeps its key, so that it is recorded once while it lasts.</summary>
    public string Key { get; set; } = "";
    public string Element { get; set; } = "";
    public string Text { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTime FoundAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public int Seen { get; set; } = 1;
    public FindingCause Cause { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string ResolvedBy { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>One comparison with an export of the existing system.</summary>
public sealed class TrialComparisonRow
{
    public int Id { get; set; }
    public int RunId { get; set; }
    public DateTime At { get; set; }
    /// <summary>When the existing system had the compared state, by its own clock. Null when the file does not say.</summary>
    public DateTime? StateTime { get; set; }
    public string FileName { get; set; } = "";
    public string By { get; set; } = "";
    public int Compared { get; set; }
    public int Mismatched { get; set; }
    /// <summary>Hand-kept switches that took the position from the existing system.</summary>
    public int Adopted { get; set; }
    public int ChangedMeanwhile { get; set; }
    public int Unreliable { get; set; }
    public int Unknown { get; set; }
    public int Missing { get; set; }
}

/// <param name="CleanSince">Since when nothing that counts against this system was found.</param>
/// <param name="CleanDays">Whole days since then that had at least one comparison.</param>
/// <param name="Gaps">Days since then without any comparison. They do not count, but do not start the count anew either.</param>
public sealed record TrialProgress(DateTime CleanSince, int CleanDays, IReadOnlyList<DateOnly> Gaps, int Open, bool Met);

public sealed record TrialView(TrialRunRow? Run, TrialProgress? Progress, IReadOnlyList<TrialFindingRow> Findings,
    IReadOnlyList<TrialComparisonRow> Comparisons, IReadOnlyList<TrialRunRow> Earlier);

/// <summary>The trial run. Starting and ending it is for administrators, explaining findings for dispatchers too.</summary>
public sealed class TrialDesk(AccessGuard guard, GridHost host, IDbContextFactory<DmsDb> factory, GridStore? store = null)
{
    public const string Source = "Probni rad";
    /// <summary>An export older than this tells nothing about the network now.</summary>
    public static readonly TimeSpan OldestState = TimeSpan.FromHours(24);

    public static string Name(FindingKind kind) => kind switch
    {
        FindingKind.Position => L("Položaj"),
        FindingKind.Model => L("Model mreže"),
        _ => L("Merenje i položaji"),
    };

    public static string Name(FindingCause cause) => cause switch
    {
        FindingCause.Model => L("Greška u modelu mreže"),
        FindingCause.Signals => L("Greška u spisku signala"),
        FindingCause.Software => L("Greška u ovom sistemu"),
        FindingCause.ExistingSystem => L("Greška u postojećem sistemu"),
        FindingCause.Field => L("Oprema ili veza na terenu"),
        FindingCause.ChangedMeanwhile => L("Promena posle izvoza"),
        _ => L("Nije objašnjeno"),
    };

    /// <summary>A finding that is this system's fault, or not explained yet, starts the count of clean days anew.</summary>
    public static bool Counts(FindingCause cause) => cause is FindingCause.Unexplained or FindingCause.Model or FindingCause.Signals or FindingCause.Software;

    public static TrialProgress Progress(TrialRunRow run, IReadOnlyList<TrialFindingRow> findings, IReadOnlyList<TrialComparisonRow> comparisons, DateTime now)
    {
        var open = findings.Count(f => f.ResolvedAt is null);
        var since = findings.Where(f => Counts(f.Cause)).Select(f => f.ResolvedAt ?? now).Append(run.StartedAt).Max();
        var compared = comparisons.Where(c => c.At >= since).Select(c => DateOnly.FromDateTime(c.At.ToLocalTime())).ToHashSet();
        var (first, today) = (DateOnly.FromDateTime(since.ToLocalTime()).AddDays(1), DateOnly.FromDateTime(now.ToLocalTime()));
        List<DateOnly> gaps = [];
        var clean = 0;
        // Only whole days count: the day the count began and today are not over yet.
        for (var day = first; day < today; day = day.AddDays(1))
            if (compared.Contains(day)) clean++;
            else gaps.Add(day);
        return new(since, clean, gaps, open, open == 0 && clean >= run.Days);
    }

    public async Task<TrialView> ViewAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var runs = await db.TrialRuns.AsNoTracking().OrderByDescending(r => r.Id).ToListAsync();
        var run = runs.FirstOrDefault(r => r.EndedAt is null);
        if (run is null) return new(null, null, [], [], runs);
        var findings = await db.TrialFindings.AsNoTracking().Where(f => f.RunId == run.Id).OrderByDescending(f => f.Id).ToListAsync();
        var comparisons = await db.TrialComparisons.AsNoTracking().Where(c => c.RunId == run.Id).OrderByDescending(c => c.Id).ToListAsync();
        return new(run, Progress(run, findings, comparisons, DateTime.UtcNow), findings, comparisons, [.. runs.Where(r => r != run)]);
    }

    public async Task<CommandResult> StartAsync(int days, string agreement)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Probni rad počinje administrator."));
        if (days is < 1 or > 365) return new(false, L("Dogovoreni broj dana mora biti od 1 do 365."));
        var world = host.World;
        if (world.Mode == OperatingMode.Simulation) return new(false, L("Probni rad traži vezu sa opremom. Na strani SCADA uključi rad sa opremom."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrialRuns.AnyAsync(r => r.EndedAt == null)) return new(false, L("Probni rad je već u toku."));
        db.TrialRuns.Add(new TrialRunRow
        {
            Mode = world.Mode, Days = days, Agreement = agreement.Trim(), StartedAt = DateTime.UtcNow, StartedBy = admin.UserName!,
        });
        await db.SaveChangesAsync();
        var readOnly = world.Engine.Snapshot.Live?.ReadOnly == true ? "" : L(" Upozorenje: server nije podešen samo za nadzor (Scada:ReadOnly).");
        var agreed = agreement.Trim() == "" ? "" : $", {agreement.Trim()}";
        host.Audit(admin.UserName!, L($"Početak probnog rada: {days} dana bez neslaganja{agreed}"));
        return new(true, L($"Probni rad je počeo.{readOnly}"));
    }

    public async Task<CommandResult> EndAsync(string outcome)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Probni rad završava administrator."));
        if (string.IsNullOrWhiteSpace(outcome)) return new(false, L("Upiši ishod probnog rada."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrialRuns.FirstOrDefaultAsync(r => r.EndedAt == null) is not { } run) return new(false, L("Probni rad nije u toku."));
        var now = DateTime.UtcNow;
        var findings = await db.TrialFindings.AsNoTracking().Where(f => f.RunId == run.Id).ToListAsync();
        var comparisons = await db.TrialComparisons.AsNoTracking().Where(c => c.RunId == run.Id).ToListAsync();
        run.Met = Progress(run, findings, comparisons, now).Met;
        (run.EndedAt, run.EndedBy, run.Outcome) = (now, admin.UserName!, outcome.Trim());
        await db.SaveChangesAsync();
        host.Audit(admin.UserName!, L($"Kraj probnog rada: {outcome.Trim()}, uslov {(run.Met ? L("ispunjen") : L("nije ispunjen"))}"));
        store?.ApplyRollout(host.World);
        return new(true, run.Met ? L("Probni rad je završen, uslov je ispunjen.") : L("Probni rad je završen, uslov nije ispunjen."));
    }

    public async Task<CommandResult> ExplainAsync(int id, FindingCause cause, string note)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Neslaganje objašnjava dispečer ili administrator."));
        if (cause == FindingCause.Unexplained) return new(false, L("Izaberi uzrok."));
        if (string.IsNullOrWhiteSpace(note)) return new(false, L("Upiši šta je utvrđeno i šta je urađeno."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrialFindings.FindAsync(id) is not { } finding) return new(false, L("Neslaganje ne postoji."));
        if (finding.ResolvedAt is not null) return new(false, L("Neslaganje je već objašnjeno."));
        (finding.Cause, finding.Note, finding.ResolvedAt, finding.ResolvedBy) = (cause, note.Trim(), DateTime.UtcNow, user.UserName!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Probni rad: objašnjeno neslaganje {finding.Element}, {Name(cause).ToLowerInvariant()}"));
        return new(true, L("Neslaganje je objašnjeno."));
    }

    /// <summary>
    /// Compares the network with an export of the existing system. Hand-kept switches take the position from the
    /// existing system, because there people keep them up to date. A telemetered switch that disagrees is a finding,
    /// unless it changed after the export was made.
    /// </summary>
    public async Task<CommandResult> CompareAsync(ExternalState state, string fileName, bool adopt)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Poređenje pokreće dispečer ili administrator."));
        var now = DateTime.UtcNow;
        var stateUtc = state.Time is { } local ? DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime() : (DateTime?)null;
        if (stateUtc is { } t && now - t > OldestState) return new(false, L($"Stanje u datoteci je od {ShowDayTime(state.Time)}, starije od 24 sata. Izvezi novo."));
        if (stateUtc is { } f && f - now > TimeSpan.FromMinutes(5)) return new(false, L("Vreme u datoteci je u budućnosti. Proveri sat postojećeg sistema."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrialRuns.FirstOrDefaultAsync(r => r.EndedAt == null) is not { } run) return new(false, L("Probni rad nije u toku."));
        var engine = host.Current;
        if (engine.Snapshot.Live is not { } live) return new(false, L("Sistem ne radi sa opremom, pa nema šta da se poredi."));

        var comparison = ShadowCheck.Compare(engine.Model, engine.Snapshot.AllClosed, live.Positions, state.Positions);
        int adopted = 0, meanwhile = 0;
        var findings = new List<(FindingKind Kind, string Key, string Element, string Text)>();
        foreach (var m in comparison.Mismatches)
        {
            string Side(bool closed) => closed ? L("uključen") : L("isključen");
            if (!m.Telemetered)
            {
                if (adopt && engine.EnterPosition(m.Switch, m.Theirs, user.UserName!).Ok) adopted++;
                else findings.Add((FindingKind.Position, $"S:{m.Id}", m.Id, L($"{m.Id}: ovde ručno upisan kao {Side(m.Ours)}, u postojećem sistemu {Side(m.Theirs)}")));
                continue;
            }
            // The journal says when the equipment reported a new position.
            var prefix = m.Id + " ";
            if (stateUtc is { } since && await db.Events.AnyAsync(e => e.RecordedAt >= since && e.Source == "Oprema" && e.Text.StartsWith(prefix)))
            {
                meanwhile++;
                continue;
            }
            findings.Add((FindingKind.Position, $"S:{m.Id}", m.Id, L($"{m.Id}: ovde {Side(m.Ours)} po signalu sa opreme, u postojećem sistemu {Side(m.Theirs)}")));
        }
        foreach (var unknown in comparison.Unknown)
            findings.Add((FindingKind.Model, $"M:{unknown.Switch}", unknown.Switch, L($"Aparat {unknown.Switch} postoji u postojećem sistemu, a nema ga u modelu mreže")));

        db.TrialComparisons.Add(new TrialComparisonRow
        {
            RunId = run.Id, At = now, StateTime = state.Time, FileName = fileName, By = user.UserName!, Compared = comparison.Compared,
            Mismatched = findings.Count(f => f.Kind == FindingKind.Position), Adopted = adopted, ChangedMeanwhile = meanwhile,
            Unreliable = comparison.Unreliable.Count, Unknown = comparison.Unknown.Count, Missing = comparison.Missing,
        });
        var added = await RecordAsync(db, run.Id, findings, L($"Poređenje {fileName}"), now);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Probni rad: poređenje {fileName}, {comparison.Compared} aparata, neslaganja {findings.Count}"));
        var parts = new List<string> { L($"Upoređeno {comparison.Compared} aparata, slaže se {comparison.Compared - comparison.Mismatches.Count}") };
        if (adopted > 0) parts.Add(L($"ručnim aparatima preuzet položaj iz postojećeg sistema: {adopted}"));
        if (meanwhile > 0) parts.Add(L($"promenjeno posle izvoza: {meanwhile}"));
        if (comparison.Unreliable.Count > 0) parts.Add(L($"bez pouzdanog položaja: {comparison.Unreliable.Count}"));
        if (comparison.Missing > 0) parts.Add(L($"nema ih u izvozu: {comparison.Missing}"));
        parts.Add(findings.Count == 0 ? L("neslaganja nema") : L($"neslaganja: {findings.Count}, novih: {added.Count}"));
        return new(findings.Count == 0, string.Join("; ", parts) + ".");
    }

    /// <summary>A disagreement still open is not recorded again, only seen once more.</summary>
    /// <returns>Texts of the new ones.</returns>
    public static async Task<List<string>> RecordAsync(DmsDb db, int run, IEnumerable<(FindingKind Kind, string Key, string Element, string Text)> findings, string source, DateTime now)
    {
        List<string> added = [];
        foreach (var (kind, key, element, text) in findings)
        {
            if (await db.TrialFindings.FirstOrDefaultAsync(f => f.RunId == run && f.Key == key && f.ResolvedAt == null) is { } open)
            {
                (open.LastSeenAt, open.Seen) = (now, open.Seen + 1);
                continue;
            }
            db.TrialFindings.Add(new TrialFindingRow { RunId = run, Kind = kind, Key = key, Element = element, Text = text, Source = source, FoundAt = now, LastSeenAt = now });
            added.Add(text);
        }
        return added;
    }

    /// <summary>For anyone signed in. The endpoint that serves it checks the sign-in.</summary>
    public async Task<byte[]?> ReportAsync()
    {
        var view = await ViewAsync();
        if (view.Run is not { } run) return null;
        var p = view.Progress!;
        static DateTime Local(DateTime utc) => utc.ToLocalTime();
        return ExcelTables.Export(
            new ExcelSheet("Pregled", ["Stavka", "Vrednost"], new object?[][]
            {
                [L("Režim"), ScadaAdministration.Name(run.Mode)],
                [L("Početak"), Local(run.StartedAt)],
                [L("Počeo"), run.StartedBy],
                [L("Dogovor"), run.Agreement],
                [L("Dogovoreno dana bez neslaganja"), run.Days],
                [L("Bez neslaganja od"), Local(p.CleanSince)],
                [L("Dana bez neslaganja, sa poređenjem"), p.CleanDays],
                [L("Dana bez poređenja"), p.Gaps.Count],
                [L("Neobjašnjenih neslaganja"), p.Open],
                [L("Uslov ispunjen"), p.Met ? L("Da") : L("Ne")],
                [L("Poređenja ukupno"), view.Comparisons.Count],
                [L("Neslaganja ukupno"), view.Findings.Count],
                [L("Izveštaj napravljen"), DateTime.Now],
            }),
            new ExcelSheet("Neslaganja", ["Broj", "Vrsta", "Element", "Opis", "Izvor", "Nađeno", "Poslednji put", "Puta", "Uzrok", "Objašnjeno", "Objasnio", "Napomena"],
                view.Findings.OrderBy(f => f.Id).Select(f => new object?[]
                {
                    f.Id, Name(f.Kind), f.Element, f.Text, f.Source, Local(f.FoundAt), Local(f.LastSeenAt), f.Seen, Name(f.Cause),
                    f.ResolvedAt is { } r ? Local(r) : null, f.ResolvedBy, f.Note,
                })),
            new ExcelSheet("Poređenja", ["Vreme", "Stanje iz postojećeg sistema", "Datoteka", "Pokrenuo", "Upoređeno", "Neslaganja", "Preuzeto ručnih", "Promenjeno posle izvoza", "Bez pouzdanog položaja", "Nepoznatih u modelu", "Nema u izvozu"],
                view.Comparisons.OrderBy(c => c.Id).Select(c => new object?[]
                {
                    Local(c.At), c.StateTime, c.FileName, c.By, c.Compared, c.Mismatched, c.Adopted, c.ChangedMeanwhile, c.Unreliable, c.Unknown, c.Missing,
                })),
            new ExcelSheet("Dani bez poređenja", ["Dan"], p.Gaps.Select(d => new object?[] { d })));
    }
}

/// <summary>
/// During a trial run, checks every 30 s that the measurements agree with the positions. A disagreement is
/// recorded once it has been seen twice in a row, so that a value arriving a moment before a position does not count.
/// </summary>
public sealed class TrialWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<TrialWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    private HashSet<string> _previous = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await CheckAsync(stoppingToken); }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning("The trial run could not be checked: {Reason}", ex.Message);
            }
        }
    }

    public async Task CheckAsync(CancellationToken cancel)
    {
        var engine = host.Current;
        var snapshot = engine.Snapshot;
        if (snapshot.Live is not { } live)
        {
            _previous = [];
            return;
        }
        await using var db = await factory.CreateDbContextAsync(cancel);
        if (await db.TrialRuns.AsNoTracking().FirstOrDefaultAsync(r => r.EndedAt == null, cancel) is not { } run) return;
        var conflicts = ShadowCheck.Measurements(engine.Model, snapshot.Topology, live, snapshot.Supply);
        var lasting = conflicts.Where(c => _previous.Contains(c.Key)).ToList();
        _previous = [.. conflicts.Select(c => c.Key)];
        if (lasting.Count == 0) return;
        var added = await TrialDesk.RecordAsync(db, run.Id, lasting.Select(c => (FindingKind.Measurement, c.Key, c.Element, c.Text)), L("Provera merenja"), DateTime.UtcNow);
        await db.SaveChangesAsync(cancel);
        foreach (var text in added) host.Audit(TrialDesk.Source, L($"Neslaganje: {text}"));
    }
}
