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
public sealed record IslandRunView(IslandRunRow Run, IslandCase? Now, double RemainingKwh, double? HoursLeft);

public sealed record IslandView(IReadOnlyList<IslandBatteryRow> Batteries, IReadOnlyList<(IslandBatteryRow Battery, IslandCase Case)> Cases,
    IReadOnlyList<IslandRunView> Running, IReadOnlyList<IslandRunRow> Ended);

public sealed class IslandDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    /// <summary>A running island is reported when its battery has less than this left.</summary>
    public const double WarnHours = 0.5;

    public static IslandSource Source(GridModel model, IslandBatteryRow b) => new(b.Name, model.BusById(b.Station).Index, b.Kw, b.Kwh, b.SocPercent);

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
        // A battery whose island runs is not offered again.
        var cases = await Task.Run(() => engine.StudyIslands([.. known.Where(b => running.All(r => r.BatteryId != b.Id)).Select(b => Source(model, b))]));
        var byName = known.ToDictionary(b => b.Name);
        var now = engine.Snapshot.Time;
        var follow = new List<IslandRunView>();
        foreach (var r in running)
        {
            var battery = known.FirstOrDefault(b => b.Id == r.BatteryId);
            var current = battery is null ? null : (await Task.Run(() => engine.StudyIslands([Source(model, battery)]))).FirstOrDefault();
            follow.Add(Follow(r, current, now));
        }
        return new(batteries, [.. cases.Select(c => (byName[c.Source.Name], c))], follow, [.. runs.Where(r => r.Status == IslandStatus.Ended).Take(20)]);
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

    public async Task<CommandResult> SaveBatteryAsync(int? id, string station, string name, double kw, double kwh, double soc)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Baterije upisuje dispečer ili administrator.");
        if (string.IsNullOrWhiteSpace(name)) return new(false, "Upiši naziv baterije.");
        if (!engine.Model.Buses.Any(b => b.Id == station)) return new(false, $"Stanica „{station}“ ne postoji.");
        if (kw is <= 0 or > 50_000 || kwh is <= 0 or > 500_000 || soc is < 0 or > 100) return new(false, "Snaga, kapacitet ili napunjenost nisu ispravni.");
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        var row = id is { } i ? await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == i && b.Scope == scope) : null;
        if (id is not null && row is null) return new(false, "Baterija ne postoji.");
        if (await db.IslandBatteries.AnyAsync(b => b.Scope == scope && b.Name == name.Trim() && b.Id != (id ?? 0))) return new(false, $"Baterija „{name.Trim()}“ već postoji.");
        if (row is null) db.IslandBatteries.Add(row = new IslandBatteryRow { Scope = scope });
        (row.Station, row.Name, row.Kw, row.Kwh, row.SocPercent, row.UpdatedAt, row.UpdatedBy) = (station, name.Trim(), kw, kwh, soc, DateTime.UtcNow, user.UserName!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Baterija za ostrvo {row.Name} ({station}): {kw:N0} kW, {kwh:N0} kWh, napunjena {soc:0}%");
        return new(true, $"Baterija {row.Name} je upisana.");
    }

    public async Task<CommandResult> RemoveBatteryAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Baterije briše dispečer ili administrator.");
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == id && b.Scope == scope) is not { } row) return new(false, "Baterija ne postoji.");
        if (await db.IslandRuns.AnyAsync(r => r.BatteryId == id && r.Status == IslandStatus.Running)) return new(false, "Ostrvo ove baterije radi.");
        db.IslandBatteries.Remove(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Obrisana baterija za ostrvo {row.Name}");
        return new(true, "Baterija je obrisana.");
    }

    /// <summary>The dispatcher has done the steps and the battery supplies the part.</summary>
    public async Task<CommandResult> StartAsync(int batteryId)
    {
        var (user, refusal) = await guard.OperatorAsync();
        if (user is null) return new(false, refusal ?? "Ostrvo pokreće dispečer u smeni.");
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == batteryId && b.Scope == scope) is not { } battery) return new(false, "Baterija ne postoji.");
        if (await db.IslandRuns.AnyAsync(r => r.BatteryId == batteryId && r.Status == IslandStatus.Running)) return new(false, "Ostrvo ove baterije već radi.");
        if ((await Task.Run(() => engine.StudyIslands([Source(engine.Model, battery)]))).FirstOrDefault() is not { } island) return new(false, "Stanica baterije ima napon, pa ostrvo nije potrebno.");
        if (!island.Fits) return new(false, $"Ostrvo ne može: {string.Join(" ", island.Problems)}");
        db.IslandRuns.Add(new IslandRunRow
        {
            Scope = scope, BatteryId = battery.Id, Battery = battery.Name, StartedAt = engine.Snapshot.Time, StartedBy = user.UserName!, Customers = island.Customers,
            LoadKw = island.LoadKw, UsableKwh = island.UsableKwh, Status = IslandStatus.Running,
        });
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Ostrvo baterije {battery.Name} pokrenuto: {island.Customers:N0} potrošača, {island.LoadKw:N0} kW");
        return new(true, $"Ostrvo je zapisano kao pokrenuto. Baterija bi trajala oko {Hours(island.Hours)}.");
    }

    public async Task<CommandResult> EndAsync(int runId, string? note)
    {
        var (user, refusal) = await guard.OperatorAsync();
        if (user is null) return new(false, refusal ?? "Ostrvo završava dispečer u smeni.");
        await using var db = await factory.CreateDbContextAsync();
        var scope = engine.Scope;
        if (await db.IslandRuns.FirstOrDefaultAsync(r => r.Id == runId && r.Scope == scope && r.Status == IslandStatus.Running) is not { } run) return new(false, "Ostrvo ne radi.");
        (run.Status, run.EndedAt, run.EndedBy, run.Note) = (IslandStatus.Ended, engine.Snapshot.Time, user.UserName!, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        // What is left is written back as the new state of charge, so that the next study starts from it.
        if (await db.IslandBatteries.FirstOrDefaultAsync(b => b.Id == run.BatteryId) is { } battery)
        {
            var left = Follow(run, null, run.EndedAt.Value).RemainingKwh;
            battery.SocPercent = Math.Clamp(IslandStudy.ReservePercent + left / battery.Kwh * 100, 0, 100);
            (battery.UpdatedAt, battery.UpdatedBy) = (DateTime.UtcNow, user.UserName!);
        }
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Ostrvo baterije {run.Battery} završeno");
        return new(true, "Ostrvo je završeno. Procena napunjenosti baterije je upisana; ispravi je kada stigne stvarna vrednost.");
    }

    public static string Hours(double? hours) => hours is not { } h ? "dok ima sunca" : h >= 1 ? $"{Math.Floor(h):0} h {(h - Math.Floor(h)) * 60:0} min" : $"{h * 60:0} min";
}
