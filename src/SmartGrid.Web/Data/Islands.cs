using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>A battery of the utility that can supply a part of the network alone (grid-forming inverter).</summary>
public sealed class IslandBatteryRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public double Kw { get; set; }
    public double Kwh { get; set; }
    /// <summary>As last entered.</summary>
    public double SocPercent { get; set; }
    /// <summary>The inverter can synchronize with the network, so the island goes back without an interruption.</summary>
    public bool Synchronizes { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public enum IslandStatus { Running, Ended }

/// <summary>An island the dispatcher has started, for following its energy and for the record.</summary>
public sealed class IslandRunRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public int BatteryId { get; set; }
    public string Battery { get; set; } = "";
    /// <summary>Network time.</summary>
    public DateTime StartedAt { get; set; }
    public string StartedBy { get; set; } = "";
    public int Customers { get; set; }
    public double LoadKw { get; set; }
    public double UsableKwh { get; set; }
    public IslandStatus Status { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? EndedBy { get; set; }
    public string? Note { get; set; }
}

/// <param name="RemainingKwh">Estimated energy above the reserve, from the energy at the start and the demand since.</param>
/// <param name="Stopped">Why the island stopped by itself, as the simulation or the estimate says.</param>
public sealed record IslandRunView(IslandRunRow Run, IslandCase? Now, double RemainingKwh, double? HoursLeft, string? Stopped = null);

public sealed record IslandView(IReadOnlyList<IslandBatteryRow> Batteries, IReadOnlyList<(IslandBatteryRow Battery, IslandCase Case)> Cases,
    IReadOnlyList<IslandRunView> Running, IReadOnlyList<IslandRunRow> Ended);

public sealed class IslandDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    /// <summary>A running island is reported when its battery has less than this left.</summary>
    public const double WarnHours = 0.5;

    public static IslandSource Source(GridModel model, IslandBatteryRow b) => new(b.Name, model.BusById(b.Station).Index, b.Kw, b.Kwh, b.SocPercent, b.Synchronizes);

    public async Task<IslandView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var batteries = await db.IslandBatteries.AsNoTracking().Where(b => b.Scope == scope).OrderBy(b => b.Name).ToListAsync();
        var model = engine.Model;
        var known = batteries.Where(b => model.Buses.Any(x => x.Id == b.Station)).ToList();
        var runs = await db.IslandRuns.AsNoTracking().Where(r => r.Scope == scope).OrderByDescending(r => r.StartedAt).Take(50).ToListAsync();
        var running = runs.Where(r => r.Status == IslandStatus.Running).ToList();
        await Task.Run(() => Resume(engine, running, known));
        // A battery whose island runs is not offered again.
        var cases = await Task.Run(() => engine.StudyIslands([.. known.Where(b => running.All(r => r.BatteryId != b.Id)).Select(b => Source(model, b))]));
        var byName = known.ToDictionary(b => b.Name);
        var now = engine.Snapshot.Time;
        var follow = new List<IslandRunView>();
        foreach (var r in running)
        {
            var battery = known.FirstOrDefault(b => b.Id == r.BatteryId);
            var current = battery is null ? null : (await Task.Run(() => engine.StudyIslands([Source(model, battery)]))).FirstOrDefault();
            follow.Add(engine.IslandRuns.FirstOrDefault(x => x.Battery == r.Battery) is { } live
                ? new(r, current, live.LeftKwh, live.HoursLeft, live.Stopped) : Follow(r, current, now));
        }
        return new(batteries, [.. cases.Select(c => (byName[c.Source.Name], c))], follow, [.. runs.Where(r => r.Status == IslandStatus.Ended).Take(20)]);
    }

    /// <summary>Islands that run by the records but that the engine does not follow, as after a restart: it follows them again from an estimate.</summary>
    public static void Resume(GridEngine engine, IReadOnlyList<IslandRunRow> running, IReadOnlyList<IslandBatteryRow> batteries)
    {
        var model = engine.Model;
        var have = engine.IslandRuns.Select(r => r.Battery).ToHashSet(StringComparer.Ordinal);
        foreach (var r in running.Where(r => !have.Contains(r.Battery)))
        {
            if (batteries.FirstOrDefault(b => b.Id == r.BatteryId) is not { } battery || !model.Buses.Any(b => b.Id == battery.Station)) continue;
            var source = Source(model, battery);
            var part = engine.StudyIslands([source]).FirstOrDefault();
            engine.StartIslandRun(source, part?.Buses ?? [source.Bus], Follow(r, part, engine.Snapshot.Time).RemainingKwh, RecordingFetch.User, since: r.StartedAt);
        }
    }

    /// <summary>What is left, assuming the demand of now has lasted since the start: a cautious estimate in the evening, when demand rises.</summary>
    public static IslandRunView Follow(IslandRunRow run, IslandCase? now, DateTime at)
    {
        var hours = Math.Max(0, (at - run.StartedAt).TotalHours);
        var net = now is { } c ? Math.Max(0, c.LoadKw - c.SolarKw) : run.LoadKw;
        var left = Math.Max(0, run.UsableKwh - net * hours);
        return new(run, now, left, net > 1e-6 ? left / net : null);
    }

    public async Task<int> CountWarningsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var runs = await db.IslandRuns.AsNoTracking().Where(r => r.Scope == scope && r.Status == IslandStatus.Running).ToListAsync();
        var now = engine.Snapshot.Time;
        return runs.Count(r => Follow(r, null, now).HoursLeft < WarnHours);
    }

    public async Task<CommandResult> SaveBatteryAsync(int? id, string station, string name, double kw, double kwh, double soc, bool synchronizes = false)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Baterije upisuje dispečer ili administrator."));
        if (string.IsNullOrWhiteSpace(name)) return new(false, L("Upiši naziv baterije."));
        if (!engine.Model.Buses.Any(b => b.Id == station)) return new(false, L($"Stanica „{station}“ ne postoji."));
        if (kw is <= 0 or > 50_000 || kwh is <= 0 or > 500_000 || soc is < 0 or > 100) return new(false, L("Snaga, kapacitet ili napunjenost nisu ispravni."));
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var row = id is { } i ? await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == i && b.Scope == scope) : null;
        if (id is not null && row is null) return new(false, L("Baterija ne postoji."));
        if (await db.IslandBatteries.AnyAsync(b => b.Scope == scope && b.Name == name.Trim() && b.Id != (id ?? 0))) return new(false, L($"Baterija „{name.Trim()}“ već postoji."));
        if (row is null) db.IslandBatteries.Add(row = new IslandBatteryRow { Scope = scope });
        (row.Station, row.Name, row.Kw, row.Kwh, row.SocPercent, row.Synchronizes, row.UpdatedAt, row.UpdatedBy) = (station, name.Trim(), kw, kwh, soc, synchronizes, DateTime.UtcNow, user.UserName!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Baterija za ostrvo {row.Name} ({station}): {kw:N0} kW, {kwh:N0} kWh, napunjena {soc:0}%") + (synchronizes ? L(", sinhronizuje se sa mrežom") : ""));
        return new(true, L($"Baterija {row.Name} je upisana."));
    }

    public async Task<CommandResult> RemoveBatteryAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Baterije briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == id && b.Scope == scope) is not { } row) return new(false, L("Baterija ne postoji."));
        if (await db.IslandRuns.AnyAsync(r => r.BatteryId == id && r.Status == IslandStatus.Running)) return new(false, L("Ostrvo ove baterije radi."));
        db.IslandBatteries.Remove(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Obrisana baterija za ostrvo {row.Name}"));
        return new(true, L("Baterija je obrisana."));
    }

    /// <summary>The dispatcher has done the steps and the battery supplies the part.</summary>
    public async Task<CommandResult> StartAsync(int batteryId)
    {
        var (user, refusal) = await guard.OperatorAsync();
        if (user is null) return new(false, refusal ?? L("Ostrvo pokreće dispečer u smeni."));
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == batteryId && b.Scope == scope) is not { } battery) return new(false, L("Baterija ne postoji."));
        if (await db.IslandRuns.AnyAsync(r => r.BatteryId == batteryId && r.Status == IslandStatus.Running)) return new(false, L("Ostrvo ove baterije već radi."));
        if ((await Task.Run(() => engine.StudyIslands([Source(engine.Model, battery)]))).FirstOrDefault() is not { } island) return new(false, L("Stanica baterije ima napon, pa ostrvo nije potrebno."));
        if (!island.Fits) return new(false, L($"Ostrvo ne može: {string.Join(" ", island.Problems)}"));
        db.IslandRuns.Add(new IslandRunRow
        {
            Scope = scope, BatteryId = battery.Id, Battery = battery.Name, StartedAt = engine.Snapshot.Time, StartedBy = user.UserName!, Customers = island.Customers,
            LoadKw = island.LoadKw, UsableKwh = island.UsableKwh, Status = IslandStatus.Running,
        });
        await db.SaveChangesAsync();
        engine.StartIslandRun(Source(engine.Model, battery), island.Buses, island.UsableKwh, user.UserName!);
        host.Audit(user.UserName!, L($"Ostrvo baterije {battery.Name} pokrenuto: {island.Customers:N0} potrošača, {island.LoadKw:N0} kW"));
        return new(true, L($"Ostrvo je zapisano kao pokrenuto. Baterija bi trajala oko {Hours(island.Hours)}."));
    }

    public async Task<CommandResult> EndAsync(int runId, string? note)
    {
        var (user, refusal) = await guard.OperatorAsync();
        if (user is null) return new(false, refusal ?? L("Ostrvo završava dispečer u smeni."));
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandRuns.FirstOrDefaultAsync(r => r.Id == runId && r.Scope == scope && r.Status == IslandStatus.Running) is not { } run) return new(false, L("Ostrvo ne radi."));
        (run.Status, run.EndedAt, run.EndedBy, run.Note) = (IslandStatus.Ended, engine.Snapshot.Time, user.UserName!, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        // What is left is written back as the new state of charge, so that the next study starts from it.
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == run.BatteryId) is { } battery)
        {
            var left = engine.IslandRuns.FirstOrDefault(x => x.Battery == run.Battery)?.LeftKwh ?? Follow(run, null, run.EndedAt.Value).RemainingKwh;
            battery.SocPercent = Math.Clamp(IslandStudy.ReservePercent + left / battery.Kwh * 100, 0, 100);
            (battery.UpdatedAt, battery.UpdatedBy) = (DateTime.UtcNow, user.UserName!);
        }
        await db.SaveChangesAsync();
        engine.EndIslandRun(run.Battery, user.UserName!);
        host.Audit(user.UserName!, L($"Ostrvo baterije {run.Battery} završeno"));
        return new(true, L("Ostrvo je završeno. Procena napunjenosti baterije je upisana; ispravi je kada stigne stvarna vrednost."));
    }

    public static string Hours(double? hours) => hours is not { } h ? L("dok ima sunca") : h >= 1 ? L($"{Math.Floor(h):0} h {(h - Math.Floor(h)) * 60:0} min") : L($"{h * 60:0} min");
}

/// <summary>
/// Offers an island when a part is without supply and a battery can carry it, as an alarm, and follows the islands that run
/// again after a restart. The dispatcher decides; nothing is switched.
/// </summary>
public sealed class IslandWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<IslandWatch> logger) : BackgroundService
{
    public const string Source = "ostrvo";
    public static TimeSpan Every { get; set; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunAsync(host, factory, stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Ostrvo: provera nije uspela"); }
            try { await Task.Delay(Every, stop); } catch (OperationCanceledException) { break; }
        }
    }

    public static async Task RunAsync(GridHost host, IDbContextFactory<DmsDb> factory, CancellationToken cancel = default)
    {
        var engine = host.Current;
        var (scope, model) = (engine.Scope, engine.Model);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var batteries = (await db.IslandBatteries.AsNoTracking().Where(b => b.Scope == scope).ToListAsync(cancel)).Where(b => model.Buses.Any(x => x.Id == b.Station)).ToList();
        var running = await db.IslandRuns.AsNoTracking().Where(r => r.Scope == scope && r.Status == IslandStatus.Running).ToListAsync(cancel);
        IslandDesk.Resume(engine, running, batteries);
        engine.SetIslandSources([.. batteries.Select(b => IslandDesk.Source(model, b))]);
        var free = batteries.Where(b => running.All(r => r.BatteryId != b.Id)).Select(b => IslandDesk.Source(model, b)).ToList();
        var alarms = new Dictionary<string, (Severity, string)>();
        foreach (var c in free.Count == 0 ? [] : engine.StudyIslands(free))
            if (c.Fits && c.Customers > 0)
                alarms[c.Source.Name] = (Severity.Warning, L($"Ostrvo: baterija {c.Source.Name} može da vrati napon za {c.Customers:N0} potrošača bez napona, oko {IslandDesk.Hours(c.Hours)}. Koraci su na strani Ostrvski rad."));
        engine.SetOutsideAlarms(Source, alarms);
    }
}
