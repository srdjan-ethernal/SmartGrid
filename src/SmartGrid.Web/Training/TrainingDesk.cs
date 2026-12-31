using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Training;

/// <summary>
/// The place of one person at one exercise. Everything on the screens of an exercise goes through it, so a command can
/// only reach the engine of that exercise. The role, the shift and the network of the computer play no part here,
/// because nothing in an exercise moves real equipment.
/// </summary>
public sealed class TrainingSeat(TrainingSession session, AccessGuard guard, bool trainee, bool instructor)
{
    private static CommandResult Denied => new(false, L("Manipulacije u ovoj vežbi radi samo polaznik"));

    public TrainingSession Session => session;
    public GridEngine Engine => session.Run.Engine;
    /// <summary>Only decide what is shown. Every command asks again.</summary>
    public bool IsTrainee => trainee;
    public bool IsInstructor => instructor;

    public Task<CommandResult> OperateAsync(Func<GridEngine, string, CommandResult> command) => AsTraineeAsync(() =>
        session.Paused ? new(false, L("Vežba je na pauzi")) : session.Run.Do(command));

    /// <summary>The first click on a switch of the trainee. Whoever only watches may look without leaving a trace.</summary>
    public SwitchPreview Preview(int sw, bool close) => session.Run.Preview(sw, close, trainee && !session.Paused);

    public Task<CommandResult> AnswerAsync(int call, TrainingAnswer answer) => AsTraineeAsync(() =>
        session.Paused ? new(false, L("Vežba je na pauzi")) : session.Run.Answer(call, answer));

    public Task<CommandResult> SetSpeedAsync(int speed) => AsTraineeAsync(() => Passing(() => session.Run.SetSpeed(speed), paused: false));

    public Task<CommandResult> PauseAsync(bool paused) => AsAnybodyAsync(() => Passing(() => new(true, ""), paused));

    public Task<CommandResult> FinishAsync() => AsAnybodyAsync(() => Passing(() =>
    {
        session.Run.Finish();
        return new(true, L("Računa se ocena"));
    }, paused: false));

    public Task<CommandResult> InjectAsync(TrainingEvent e) => RunAsync(async () =>
        instructor && await guard.RequireAsync([Roles.Administrator]) is not null ? Told(session.Run.Inject(e)) : new(false, L("Događaje zadaje samo instruktor")));

    private CommandResult Passing(Func<CommandResult> change, bool paused)
    {
        session.Paused = paused;
        var result = change();
        session.Notify();
        return result;
    }

    private Task<CommandResult> AsTraineeAsync(Func<CommandResult> action) => RunAsync(async () =>
        trainee && await guard.RequireAsync(Roles.All) is { } user && user.UserName == session.Trainee ? Told(action()) : Denied);

    /// <summary>The engine has drawn the screens before the record of the exercise was complete.</summary>
    private CommandResult Told(CommandResult result)
    {
        session.Notify();
        return result;
    }

    private Task<CommandResult> AsAnybodyAsync(Func<CommandResult> action) => RunAsync(async () =>
        await guard.RequireAsync(Roles.All) is { } user && (user.UserName == session.Trainee || user.Role == Roles.Administrator) ? action() : Denied);

    private static async Task<CommandResult> RunAsync(Func<Task<CommandResult>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { return new(false, L("Baza ne odgovara. Pokušaj ponovo.")); }
    }
}

/// <param name="Problem">Why it cannot be done in the network that is active now, null when it can.</param>
public sealed record TrainingOffer(int Id, TrainingScenario Scenario, string Network, string? Problem);

/// <summary>A row of the list, without the long record.</summary>
public sealed record TrainingLine(int Id, string Name, string Trainee, string TraineeName, TrainingRunStatus Status, DateTime CreatedAt, DateTime? StartedAt, int? Points, bool? Passed);

/// <param name="Grade">Null when the exercise was interrupted.</param>
public sealed record TrainingResult(TrainingRunRow Row, TrainingScenario Scenario, TrainingRecord? Record, TrainingGrade? Grade);

/// <summary>Preparing, choosing and concluding exercises. The instructor is an administrator.</summary>
public sealed partial class TrainingDesk(AccessGuard guard, TrainingHall hall, GridHost host, DutyRoster roster, IDbContextFactory<DmsDb> factory, WorkFeed feed, TimeProvider clock)
{
    public const int MaxText = 2000, MaxName = 100;
    private static CommandResult Denied => new(false, L("Nemaš pravo na ovu radnju ili je prijava istekla"));

    private DateTime Utc => clock.GetUtcNow().UtcDateTime;
    private Task<DmsUser?> InstructorAsync() => guard.RequireAsync([Roles.Administrator]);

    public async Task<IReadOnlyList<TrainingOffer>> OffersAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        var model = host.Current.Model;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.TrainingScenarios.AsNoTracking().Where(s => !s.Archived).OrderBy(s => s.Id).ToListAsync();
        return [.. rows.Select(r => (Row: r, Scenario: Read(r.Json))).Select(x => new TrainingOffer(x.Row.Id, x.Scenario, x.Row.Network, x.Scenario.Problems(model).FirstOrDefault()))];
    }

    /// <summary>Own exercises, and those of everybody for the instructor.</summary>
    public async Task<IReadOnlyList<TrainingLine>> RunsAsync(int count = 100)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await db.TrainingRuns.AsNoTracking().Where(r => user.Role == Roles.Administrator || r.Trainee == user.UserName)
            .OrderByDescending(r => r.Id).Take(count)
            .Select(r => new TrainingLine(r.Id, r.Name, r.Trainee, r.TraineeName, r.Status, r.CreatedAt, r.StartedAt, r.Points, r.Passed)).ToListAsync();
    }

    /// <summary>Who may be given an exercise.</summary>
    public async Task<IReadOnlyList<(string UserName, string Name)>> TraineesAsync()
    {
        if (await InstructorAsync() is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        var users = await db.Users.AsNoTracking().Where(u => u.Active && Roles.All.Contains(u.Role)).OrderBy(u => u.DisplayName).Select(u => new { u.UserName, u.DisplayName }).ToListAsync();
        return [.. users.Select(u => (u.UserName!, u.DisplayName))];
    }

    public async Task<TrainingScenario?> ScenarioAsync(int id)
    {
        if (await InstructorAsync() is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await db.TrainingScenarios.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && !s.Archived) is { } row ? Read(row.Json) : null;
    }

    /// <param name="id">0 for a new one.</param>
    public async Task<CommandResult> SaveAsync(int id, TrainingScenario scenario)
    {
        if (await InstructorAsync() is not { } user) return Denied;
        var model = host.Current.Model;
        if (scenario.Problems(model) is [var problem, ..]) return new(false, problem);
        if (scenario.Name.Length > MaxName || scenario.Goal.Length > MaxText || scenario.Events.Any(e => e.Text.Length > 300)) return new(false, L("Tekst je predugačak."));
        await using var db = await factory.CreateDbContextAsync();
        var row = id == 0 ? null : await db.TrainingScenarios.FindAsync(id);
        if (id != 0 && row is not { Archived: false }) return new(false, L("Vežba više ne postoji"));
        if (row is null) db.TrainingScenarios.Add(row = new() { CreatedBy = user.UserName!, CreatedAt = Utc });
        Fill(row, scenario, model);
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, L("Vežba je sačuvana"));
    }

    private static TrainingScenario Read(string json) => JsonSerializer.Deserialize<TrainingScenario>(json)!;

    private static void Fill(TrainingScenarioRow row, TrainingScenario scenario, GridModel model) =>
        (row.Name, row.Json, row.Network) = (scenario.Name.Trim(), JsonSerializer.Serialize(scenario with { Name = scenario.Name.Trim() }), model.Name);

    public async Task<CommandResult> ProposeAsync(CancellationToken cancel = default)
    {
        if (await InstructorAsync() is not { } user) return Denied;
        var model = host.Current.Model;
        var proposals = await Task.Run(() => TrainingProposals.For(model, DateOnly.FromDateTime(clock.GetLocalNow().DateTime), cancel), cancel);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var known = (await db.TrainingScenarios.Where(s => !s.Archived && s.Network == model.Name).Select(s => s.Name).ToListAsync(cancel)).ToHashSet();
        var added = proposals.Where(p => !known.Contains(p.Name)).ToList();
        foreach (var scenario in added)
        {
            var row = new TrainingScenarioRow { CreatedBy = user.UserName!, CreatedAt = Utc };
            Fill(row, scenario, model);
            db.TrainingScenarios.Add(row);
        }
        await db.SaveChangesAsync(cancel);
        feed.Notify();
        return added.Count > 0 ? new(true, L($"Dodato vežbi: {added.Count}. Pregledaj ih i prilagodi."))
            : new(false, proposals.Count > 0 ? L("Predložene vežbe su već na spisku") : L("U ovoj mreži nije nađen kvar posle kog napon može da se vrati sa druge strane, pa nema predloga"));
    }

    /// <summary>
    /// An exercise from a day that has happened: the faults of the network that tripped a breaker that day, at the same
    /// moments and on the same sections, as far as the crews have found the section. The trainee does it again.
    /// </summary>
    public async Task<CommandResult> FromDayAsync(DateOnly day, bool indicators)
    {
        if (await InstructorAsync() is not { } user) return Denied;
        var engine = host.Current;
        var model = engine.Model;
        var (from, to) = (day.ToDateTime(TimeOnly.MinValue), day.AddDays(1).ToDateTime(TimeOnly.MinValue));
        await using var db = await factory.CreateDbContextAsync();
        var outages = await db.Outages.AsNoTracking()
            .Where(o => o.Scope == engine.Scope && o.Origin == OutageOrigin.Trip && o.Section != null && o.StartedAt >= from && o.StartedAt < to)
            .OrderBy(o => o.StartedAt).Select(o => new { o.StartedAt, o.Section }).ToListAsync();
        var faults = outages.Where(o => model.Branches.Any(b => b.Id == o.Section)).DistinctBy(o => o.Section).Take(TrainingScenario.MaxEvents).ToList();
        if (faults.Count == 0)
            return new(false, outages.Count == 0 ? L($"Za {ShowDay(day)} nema ispada sa upisanom deonicom kvara.") : L("Deonice kvarova tog dana ne postoje u mreži koja je sada u radu."));
        var start = faults[0].StartedAt.AddMinutes(-10);
        start = start.Date == day.ToDateTime(TimeOnly.MinValue) ? start : day.ToDateTime(TimeOnly.MinValue);
        var minutes = (int)Math.Clamp((faults[^1].StartedAt - start).TotalMinutes + 120, TrainingScenario.MinMinutes, TrainingScenario.MaxMinutes);
        var events = faults.Where(f => (f.StartedAt - start).TotalMinutes < minutes)
            .Select(f => new TrainingEvent(Math.Round((f.StartedAt - start).TotalMinutes, 1), TrainingEventKind.Fault, f.Section!)).ToList();
        var scenario = new TrainingScenario(L($"Dan {ShowDay(day)}: {events.Count} {(events.Count == 1 ? L("kvar") : L("kvarova"))}"),
            L($"Ponavlja se stvarni dan: ispadi na istim deonicama i u isto vreme kao {ShowDay(day)}. Vrati napon što pre, bez manipulacija na kvar."),
            start, minutes, 100, false, events) { Indicators = indicators };
        if (scenario.Problems(model) is [var problem, ..]) return new(false, problem);
        var row = new TrainingScenarioRow { CreatedBy = user.UserName!, CreatedAt = Utc };
        Fill(row, scenario, model);
        db.TrainingScenarios.Add(row);
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, L($"Napravljena je vežba „{scenario.Name}“. Pregledaj je i prilagodi."));
    }

    public async Task<CommandResult> ArchiveAsync(int id)
    {
        if (await InstructorAsync() is null) return Denied;
        await using var db = await factory.CreateDbContextAsync();
        var done = await db.TrainingScenarios.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Archived, true));
        feed.Notify();
        return done > 0 ? new(true, L("Vežba je sklonjena sa spiska. Rezultati ostaju.")) : new(false, L("Vežba ne postoji"));
    }

    public async Task<CommandResult> AssignAsync(int scenarioId, string trainee)
    {
        if (await InstructorAsync() is not { } user) return Denied;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == trainee && u.Active && Roles.All.Contains(u.Role)) is not { } person) return new(false, L("Izaberi polaznika"));
        if (await AddAsync(db, scenarioId, person, user.UserName!) is null) return new(false, L("Vežba više ne postoji"));
        feed.Notify();
        return new(true, L($"Vežba je zadata. Polaznik: {person.DisplayName}"));
    }

    private async Task<TrainingRunRow?> AddAsync(DmsDb db, int scenarioId, DmsUser person, string assignedBy)
    {
        if (await db.TrainingScenarios.AsNoTracking().FirstOrDefaultAsync(s => s.Id == scenarioId && !s.Archived) is not { } scenario) return null;
        var row = new TrainingRunRow
        {
            ScenarioId = scenario.Id, Name = scenario.Name, ScenarioJson = scenario.Json, Network = scenario.Network, Trainee = person.UserName!, TraineeName = person.DisplayName,
            AssignedBy = assignedBy, Status = TrainingRunStatus.Assigned, CreatedAt = Utc,
        };
        db.TrainingRuns.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    /// <summary>Takes back an exercise that has not begun.</summary>
    public async Task<CommandResult> WithdrawAsync(int id)
    {
        if (await InstructorAsync() is null) return Denied;
        await using var db = await factory.CreateDbContextAsync();
        var done = await db.TrainingRuns.Where(r => r.Id == id && r.Status == TrainingRunStatus.Assigned).ExecuteDeleteAsync();
        feed.Notify();
        return done > 0 ? new(true, L("Zadata vežba je povučena")) : new(false, L("Vežba je već počela"));
    }

    /// <summary>Begins an exercise that was given to this user.</summary>
    public async Task<(int? Id, string? Refusal)> StartAsync(int id)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return (null, Denied.Message);
        if (Refusal(user) is { } refusal) return (null, refusal);
        await using (var db = await factory.CreateDbContextAsync())
            if (!await db.TrainingRuns.AnyAsync(r => r.Id == id && r.Trainee == user.UserName)) return (null, L("Ova vežba nije zadata tebi"));
        var result = await hall.BeginAsync(id, host.Current.Model);
        return result.Ok ? (id, null) : (null, result.Message);
    }

    /// <summary>Begins an exercise of one's own choice.</summary>
    public async Task<(int? Id, string? Refusal)> ChooseAsync(int scenarioId)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return (null, Denied.Message);
        if (Refusal(user) is { } refusal) return (null, refusal);
        await using var db = await factory.CreateDbContextAsync();
        if (await AddAsync(db, scenarioId, user, "") is not { } row) return (null, L("Vežba više ne postoji"));
        var result = await hall.BeginAsync(row.Id, host.Current.Model);
        if (result.Ok) return (row.Id, null);
        await db.TrainingRuns.Where(r => r.Id == row.Id && r.Status == TrainingRunStatus.Assigned).ExecuteDeleteAsync();
        return (null, result.Message);
    }

    /// <summary>Whoever watches over the real network must not be busy with an imaginary one.</summary>
    private string? Refusal(DmsUser user) => host.Current.Snapshot.Live is { Trial: false } && roster.State.IsOnDuty(user.UserName)
        ? L("U smeni si i pratiš stvarnu mrežu. Vežbu možeš da počneš kada predaš smenu.") : null;

    /// <summary>A place at an exercise in progress: the trainee works, the instructor watches. Nobody else comes in.</summary>
    public async Task<TrainingSeat?> SeatAsync(int id) => hall.Find(id) is { } session && await guard.RequireAsync(Roles.All) is { } user
        && (user.UserName == session.Trainee || user.Role == Roles.Administrator)
        ? new(session, guard, user.UserName == session.Trainee, user.Role == Roles.Administrator) : null;

    public async Task<TrainingResult?> ResultAsync(int id)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrainingRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && (user.Role == Roles.Administrator || r.Trainee == user.UserName)) is not { } row) return null;
        var scenario = Read(row.ScenarioJson);
        // What will happen in an exercise is a secret until its end.
        if (row.Status is TrainingRunStatus.Assigned or TrainingRunStatus.Running && user.Role != Roles.Administrator) scenario = scenario with { Events = [] };
        var record = row.RecordJson is { } json ? JsonSerializer.Deserialize<TrainingRecord>(json) : null;
        return new(row, scenario, record, record is null ? null : TrainingScore.Grade(record));
    }

    public async Task<CommandResult> ConcludeAsync(int id, bool passed, string comment)
    {
        if (await InstructorAsync() is not { } user) return Denied;
        if (comment.Length > MaxText) return new(false, L("Komentar je predugačak"));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.TrainingRuns.FindAsync(id) is not { Status: TrainingRunStatus.Finished } row) return new(false, L("Vežba nije završena"));
        if (row.Trainee == user.UserName) return new(false, L("Sopstvenu vežbu zaključuje drugi instruktor"));
        (row.Passed, row.Comment, row.ConcludedBy, row.ConcludedAt) = (passed, comment.Trim(), user.UserName!, Utc);
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, L("Zaključak je sačuvan"));
    }
}
