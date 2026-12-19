using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="Fingerprint">The network it was made for. Another network makes it old.</param>
public sealed record ContingencyRun(string Scope, string Fingerprint, ContingencyResult Result, string MadeBy);

/// <summary>One N-1 as it was made, kept so that it outlives a restart and the next one can be compared with it.</summary>
public sealed class ContingencyRunRow
{
    public long Id { get; set; }
    public string Scope { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    /// <summary>Grid time of the calculation.</summary>
    public DateTime MadeAt { get; set; }
    public string MadeBy { get; set; } = "";
    public string Json { get; set; } = "";
}

/// <summary>
/// N-1 takes a search for switching after every possible fault, so it is made in the background on request or at night, kept
/// in the database and read until the network changes. The plan of investments and the overview for the management read the latest one.
/// </summary>
public sealed class ContingencyChecks(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<ContingencyChecks> logger)
{
    /// <summary>The nightly check: made by nobody.</summary>
    public const string Nightly = "noćna provera";
    /// <summary>So many runs of a scope are kept.</summary>
    public const int Kept = 10;

    private static readonly JsonSerializerOptions Options = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly Lock _lock = new();
    private readonly Dictionary<string, ContingencyRun> _results = [];
    private readonly HashSet<string> _read = [];
    private (string Scope, int Done, int Total)? _running;
    private Task _last = Task.CompletedTask;

    /// <summary>The last background calculation, for tests.</summary>
    public Task Last { get { lock (_lock) return _last; } }

    /// <summary>The latest result of this scope, with whether the network has changed since.</summary>
    public (ContingencyResult? Result, bool Old) Latest(GridEngine engine)
    {
        var run = Run(engine.Scope);
        return run is null ? (null, false) : (run.Result, run.Fingerprint != EngineState.Fingerprint(engine.Model));
    }

    /// <summary>Who made the latest one: a user or <see cref="Nightly"/>.</summary>
    public string? MadeBy(GridEngine engine) => Run(engine.Scope)?.MadeBy;

    /// <summary>The latest result, only if it was made for the network as it is now.</summary>
    public ContingencyResult? Fresh(GridEngine engine) => Latest(engine) is ({ } result, false) ? result : null;

    public (int Done, int Total)? Progress(string scope)
    {
        lock (_lock) return _running is { } r && r.Scope == scope ? (r.Done, r.Total) : null;
    }

    public bool IsRunning { get { lock (_lock) return _running is not null; } }

    private ContingencyRun? Run(string scope)
    {
        lock (_lock)
        {
            if (_results.TryGetValue(scope, out var run)) return run;
            if (_read.Contains(scope)) return null;
        }
        ContingencyRun? found = null;
        try
        {
            using var db = factory.CreateDbContext();
            if (db.ContingencyRuns.AsNoTracking().Where(r => r.Scope == scope).OrderByDescending(r => r.Id).FirstOrDefault() is { } row)
                found = Read(row);
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is JsonException)
        {
            logger.LogWarning("The saved N-1 could not be read: {Reason}", ex.Message);
        }
        lock (_lock)
        {
            _read.Add(scope);
            if (found is not null) _results.TryAdd(scope, found);
            return _results.GetValueOrDefault(scope);
        }
    }

    private static ContingencyRun? Read(ContingencyRunRow row) =>
        JsonSerializer.Deserialize<ContingencyResult>(row.Json, Options) is { } result ? new(row.Scope, row.Fingerprint, result, row.MadeBy) : null;

    public CommandResult Start(GridEngine engine, string user)
    {
        var model = engine.Model;
        var sections = ContingencyStudy.Sections(model, Topology.Trace(model, model.NormalState())).Count;
        if (sections == 0) return new(false, L("Nema izvoda pod naponom u osnovnom stanju."));
        var total = sections + SupplyContingencyStudy.Count(model);
        lock (_lock)
        {
            if (_running is not null) return new(false, L("Proračun je već u toku."));
            _running = (engine.Scope, 0, total);
        }
        var nightly = user == Nightly;
        host.Audit(nightly ? "Sistem" : user, nightly ? L($"Pokrenuta noćna provera N-1 za {sections} delova mreže između aparata i {total - sections} elemenata iznad izvoda") : L($"Pokrenuta provera N-1 za {sections} delova mreže između aparata i {total - sections} elemenata iznad izvoda"));
        var task = Task.Run(async () =>
        {
            try
            {
                var fingerprint = EngineState.Fingerprint(model);
                var previous = Run(engine.Scope);
                var result = engine.StudyContingencies((done, all) => { lock (_lock) _running = (engine.Scope, done, all); });
                var run = new ContingencyRun(engine.Scope, fingerprint, result, user);
                lock (_lock) _results[engine.Scope] = run;
                await SaveAsync(run);
                if (nightly) Warn(engine, previous?.Fingerprint == fingerprint ? previous.Result : null, result);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "N-1 could not be calculated");
            }
            finally
            {
                lock (_lock) _running = null;
            }
        });
        lock (_lock) _last = task;
        return new(true, L($"Provera je pokrenuta za {sections} delova mreže i {total - sections} elemenata iznad izvoda. Strana se sama osvežava."));
    }

    private async Task SaveAsync(ContingencyRun run)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            db.ContingencyRuns.Add(new() { Scope = run.Scope, Fingerprint = run.Fingerprint, MadeAt = run.Result.From, MadeBy = run.MadeBy, Json = JsonSerializer.Serialize(run.Result, Options) });
            await db.SaveChangesAsync();
            var old = await db.ContingencyRuns.Where(r => r.Scope == run.Scope).OrderByDescending(r => r.Id).Skip(Kept).Select(r => r.Id).ToListAsync();
            if (old.Count > 0) await db.ContingencyRuns.Where(r => old.Contains(r.Id)).ExecuteDeleteAsync();
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            logger.LogWarning("N-1 could not be saved: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// What has lost its reserve since the previous check of the same network. Without one everything without a reserve is new.
    /// </summary>
    public static IReadOnlyDictionary<string, (Severity Severity, string Text)> News(ContingencyResult? previous, ContingencyResult result)
    {
        var alarms = new Dictionary<string, (Severity, string)>();
        var weak = previous?.Feeders.Where(f => f.Lost > 0).Select(f => f.Id).ToHashSet() ?? [];
        foreach (var f in result.Feeders.Where(f => f.Lost > 0 && !weak.Contains(f.Id)))
            alarms[$"n1:{f.Id}"] = (Severity.Warning, L($"N-1: izvod {f.Id} je bez rezerve. Posle kvara na {f.Worst} {f.WorstCustomers} potrošača čeka popravku."));
        var before = previous?.Supply.Where(s => s.WaitCrew > 0 || s.Overloaded).Select(s => s.Element).ToHashSet() ?? [];
        foreach (var s in result.Supply.Where(s => (s.WaitCrew > 0 || s.Overloaded) && !before.Contains(s.Element)))
            alarms[$"n1:{s.Element}"] = (Severity.Warning, s.WaitCrew > 0
                ? L($"N-1: posle ispada {s.Name} {s.WaitCrew} potrošača ostaje bez napona do popravke.")
                : L($"N-1: posle ispada {s.Name} {s.SupplyOverloaded} je opterećen {s.SupplyLoading:0}%."));
        return alarms;
    }

    /// <summary>New places without a reserve become alarms until the next nightly check.</summary>
    private void Warn(GridEngine engine, ContingencyResult? previous, ContingencyResult result)
    {
        var alarms = News(previous, result);
        engine.SetStudyAlarms(alarms);
        if (alarms.Count > 0) host.Audit("Sistem", L($"Noćna provera N-1 našla je {alarms.Count} novih mesta bez rezerve"));
    }

    /// <summary>Once a night, in grid time, when no check of this day has been made yet for this network.</summary>
    public bool Due(GridEngine engine, int nightFrom, int nightTo)
    {
        var now = engine.Snapshot.Time;
        if (IsRunning || now.Hour < nightFrom || now.Hour >= nightTo) return false;
        var run = Run(engine.Scope);
        return run is null || run.Result.From.Date < now.Date || run.Fingerprint != EngineState.Fingerprint(engine.Model);
    }
}

/// <summary>Makes N-1 at night, so that the morning shift finds it ready, and tells of new places without a reserve.</summary>
public sealed class ContingencyWatch(GridHost host, ContingencyChecks checks, IConfiguration configuration, ILogger<ContingencyWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var (from, to) = (configuration.GetValue("Contingency:NightFrom", 1), configuration.GetValue("Contingency:NightTo", 5));
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (host.Current is var engine && checks.Due(engine, from, to)) checks.Start(engine, ContingencyChecks.Nightly);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The nightly N-1 could not be started");
            }
        }
    }
}

/// <summary>For pages: who may start it.</summary>
public sealed class ContingencyDesk(AccessGuard guard, GridEngine engine, ContingencyChecks checks)
{
    public async Task<(ContingencyResult? Result, bool Old, (int Done, int Total)? Progress)> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return (null, false, null);
        var (result, old) = checks.Latest(engine);
        return (result, old, checks.Progress(engine.Scope));
    }

    public string? MadeBy => checks.MadeBy(engine);

    public async Task<CommandResult> StartAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Proveru pokreće dispečer ili administrator."));
        return checks.Start(engine, user.UserName!);
    }
}
