using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>What one feeder has used in one day, by the hour. Follows the feeder by its identifier, also when the network changes.</summary>
public sealed class LoadDayRow
{
    public long Id { get; set; }
    /// <summary>See <see cref="EngineState.Scope"/>.</summary>
    public string Scope { get; set; } = "";
    public string Feeder { get; set; } = "";
    public DateOnly Day { get; set; }
    /// <summary>24 averages in kW, null where nobody knows.</summary>
    public double?[] Kw { get; set; } = [];
    /// <summary>From a file. Hours that the system has measured itself are never replaced by one.</summary>
    public bool Imported { get; set; }

    public LoadDay ToDay() => new(Day, Kw);
}

/// <summary>Average temperature of a day in the area, measured or expected.</summary>
public sealed class TemperatureRow
{
    public DateOnly Day { get; set; }
    public double Celsius { get; set; }
    public string User { get; set; } = "";
    /// <summary>UTC.</summary>
    public DateTime EnteredAt { get; set; }
}

public static class LoadRecords
{
    /// <summary>Part of the save that writes everything else, so a day can never be ahead of the state.</summary>
    internal static async Task SaveAsync(DmsDb db, SaveBatch batch, CancellationToken cancel)
    {
        var (scope, feeders) = (batch.State.Scope, batch.Feeders);
        foreach (var hours in batch.LoadHours.GroupBy(h => DateOnly.FromDateTime(h.Time)))
        {
            var day = hours.Key;
            var rows = await db.LoadDays.Where(r => r.Scope == scope && r.Day == day).ToDictionaryAsync(r => r.Feeder, cancel);
            for (var f = 0; f < feeders.Count; f++)
            {
                if (hours.All(h => h.Kw[f] is null)) continue;
                if (!rows.TryGetValue(feeders[f], out var row)) db.LoadDays.Add(row = new() { Scope = scope, Feeder = feeders[f], Day = day, Kw = new double?[24] });
                // A new array, otherwise nobody notices the change.
                double?[] kw = [.. row.Kw];
                foreach (var h in hours) if (h.Kw[f] is { } value) kw[h.Time.Hour] = value;
                (row.Kw, row.Imported) = (kw, false);
            }
        }
    }

    /// <summary>The measurements follow a network that got another name.</summary>
    internal static async Task CarryAsync(DmsDb db, string old, string scope)
    {
        await db.LoadDays.Where(r => r.Scope == scope && db.LoadDays.Any(o => o.Scope == old && o.Feeder == r.Feeder && o.Day == r.Day)).ExecuteDeleteAsync();
        await db.LoadDays.Where(r => r.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(r => r.Scope, scope));
    }
}

/// <summary>
/// Learns the demand of every feeder once a day, and at once after a temperature or a file has been entered. Commands never
/// wait for it: until it has finished, plans use the forecast of yesterday or the usual curves.
/// </summary>
public sealed class LoadForecaster(GridHost host, IDbContextFactory<DmsDb> factory, WorkFeed feed, ILogger<LoadForecaster> logger, ModelBook? models = null) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>The last hour of a day is closed by the first measurement of the next one and then saved.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (GridEngine Engine, DateOnly Day)? _learned;

    /// <summary>First day that the last forecast does not know.</summary>
    public DateOnly? LearnedFor => _learned is { } l && l.Engine == host.Current ? l.Day : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await RefreshAsync(force: false, stoppingToken); }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning("The demand could not be learned: {Reason}", ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The network can be watched and operated without a forecast.
                logger.LogError(ex, "The demand could not be learned");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <param name="force">Something that the forecast rests on has changed.</param>
    public async Task RefreshAsync(bool force, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            var engine = host.Current;
            var today = DateOnly.FromDateTime(engine.Snapshot.Time - Settling);
            if (!force && _learned == (engine, today)) return;
            var (scope, from) = (engine.Scope, today.AddDays(-FeederForecast.Window - 1));
            await using var db = await factory.CreateDbContextAsync(cancel);
            var temperatures = await db.Temperatures.AsNoTracking().Where(t => t.Day >= from).ToDictionaryAsync(t => t.Day, t => t.Celsius, cancel);
            var rows = await db.LoadDays.AsNoTracking().Where(r => r.Scope == scope && r.Day >= from && r.Day < today).ToListAsync(cancel);
            var forecast = rows.Count == 0 ? null : await Task.Run(() => LoadForecast.Learn(rows.Select(r => (r.Feeder, r.ToDay())), temperatures), cancel);
            engine.SetForecast(forecast);
            // The simple forecast already serves while the network learns.
            if (forecast is not null && models is { Learning: true } && models.State(ForecastNetwork.Name) is ModelState.On or ModelState.Shadow)
                engine.SetForecast(await Task.Run(() => ForecastNetwork.Learn(forecast, rows.Select(r => (r.Feeder, r.ToDay())), models!.Shown(ForecastNetwork.Name), cancel), cancel));
            _learned = (engine, today);
        }
        finally { _gate.Release(); }
        feed.Notify();
    }
}

/// <param name="New">Days that nobody knew yet.</param>
/// <param name="Replaced">Days from an earlier file.</param>
/// <param name="Kept">Days that the system has measured itself. Only their empty hours are filled in.</param>
public sealed record DemandPreview(int New, int Replaced, int Kept, int Temperatures, IReadOnlyList<ImportMessage> Problems);

/// <summary>Everything people enter for the forecast.</summary>
public sealed class ForecastDesk(IDbContextFactory<DmsDb> factory, GridHost host, AccessGuard guard, LoadForecaster forecaster)
{
    public const int ExportedDays = 28;
    private const int Batch = 1000;

    public async Task<IReadOnlyDictionary<DateOnly, TemperatureRow>> TemperaturesAsync(DateOnly from, DateOnly to)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Temperatures.AsNoTracking().Where(t => t.Day >= from && t.Day <= to).ToDictionaryAsync(t => t.Day);
    }

    public async Task<IReadOnlyList<LoadDay>> MeasuredAsync(string feeder, DateOnly from)
    {
        var scope = host.Current.Scope;
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await db.LoadDays.AsNoTracking().Where(r => r.Scope == scope && r.Feeder == feeder && r.Day >= from).OrderBy(r => r.Day).ToListAsync()).Select(r => r.ToDay())];
    }

    /// <param name="values">Null deletes the temperature of that day.</param>
    public async Task<CommandResult> SetTemperaturesAsync(IReadOnlyDictionary<DateOnly, double?> values)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return Denied;
        if (values.FirstOrDefault(v => v.Value is < ExcelDemand.MinCelsius or > ExcelDemand.MaxCelsius || v.Value is { } c && !double.IsFinite(c)) is { Value: not null } wrong)
            return new(false, L($"{wrong.Value:0.#} °C nije moguća temperatura"));
        await using var db = await factory.CreateDbContextAsync();
        var days = values.Keys.ToList();
        var rows = await db.Temperatures.Where(t => days.Contains(t.Day)).ToDictionaryAsync(t => t.Day);
        var changes = new List<string>();
        foreach (var (day, celsius) in values.OrderBy(v => v.Key))
        {
            rows.TryGetValue(day, out var row);
            if (row?.Celsius == celsius) continue;
            changes.Add(celsius is { } c ? $"{ShowShort(day)} {c:0.#} °C" : L($"{ShowShort(day)} obrisana"));
            if (celsius is not { } value) { db.Temperatures.Remove(row!); continue; }
            if (row is null) db.Temperatures.Add(row = new() { Day = day });
            (row.Celsius, row.User, row.EnteredAt) = (value, user.UserName!, DateTime.UtcNow);
        }
        if (changes.Count == 0) return new(true, L("Nema izmena"));
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Srednja temperatura: {string.Join(", ", changes)}"));
        await forecaster.RefreshAsync(force: true);
        return new(true, L("Temperatura je sačuvana i prognoza je ponovo izračunata"));
    }

    public async Task<DemandPreview> PreviewAsync(DemandFile file)
    {
        var (engine, problems) = (host.Current, new List<ImportMessage>());
        var known = Identifiers(engine);
        var today = DateOnly.FromDateTime(engine.Snapshot.Time);
        foreach (var line in file.Days)
        {
            if (!known.ContainsKey(line.Feeder)) problems.Add(new(MessageLevel.Error, L($"Potrošnja, red {line.Row}"), L($"Izvod „{line.Feeder}“ ne postoji u aktivnoj mreži.")));
            if (line.Day.Day >= today) problems.Add(new(MessageLevel.Error, L($"Potrošnja, red {line.Row}"), L($"{ShowDay(line.Day.Day)} još nije prošao.")));
        }
        if (problems.Count > 0) return new(0, 0, 0, 0, problems);
        await using var db = await factory.CreateDbContextAsync();
        var old = await ExistingAsync(db, engine.Scope, file, tracked: false);
        int Count(Func<LoadDayRow?, bool> which) => file.Days.Count(l => which(old.GetValueOrDefault((known[l.Feeder], l.Day.Day))));
        return new(Count(r => r is null), Count(r => r is { Imported: true }), Count(r => r is { Imported: false }), file.Temperatures.Count, []);
    }

    public async Task<CommandResult> ImportAsync(DemandFile file, string fileName)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } user) return Denied;
        DemandPreview preview;
        // The network must not change meanwhile, and the next save would only wait for the database.
        await host.SaveGate.WaitAsync();
        try
        {
            preview = await PreviewAsync(file);
            if (preview.Problems.Count > 0) return new(false, L("Mreža se u međuvremenu promenila, pa datoteka više ne odgovara. Izaberi je ponovo."));
            var (engine, known) = (host.Current, Identifiers(host.Current));
            var scope = engine.Scope;
            await using var db = await factory.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            foreach (var lines in file.Days.Chunk(Batch))
            {
                var old = await ExistingAsync(db, scope, file with { Days = lines }, tracked: true);
                foreach (var line in lines)
                {
                    var feeder = known[line.Feeder];
                    if (!old.TryGetValue((feeder, line.Day.Day), out var row)) db.LoadDays.Add(row = new() { Scope = scope, Feeder = feeder, Day = line.Day.Day, Imported = true });
                    // Hours from before the system was started, or while it was off, are still missing in a day of its own.
                    row.Kw = row.Imported ? line.Day.Kw : [.. row.Kw.Select((kw, h) => kw ?? line.Day.Kw[h])];
                }
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
            var temperatures = await db.Temperatures.ToDictionaryAsync(t => t.Day);
            foreach (var (day, celsius) in file.Temperatures)
            {
                if (!temperatures.TryGetValue(day, out var row)) db.Temperatures.Add(row = new() { Day = day });
                if (row.Celsius != celsius || row.User == "") (row.Celsius, row.User, row.EnteredAt) = (celsius, user.UserName!, DateTime.UtcNow);
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        finally { host.SaveGate.Release(); }
        host.Audit(user.UserName!, L($"Uvezena merenja potrošnje iz datoteke „{fileName}“: {preview.New + preview.Replaced:N0} dana po izvodu, {preview.Temperatures:N0} temperatura"));
        await forecaster.RefreshAsync(force: true);
        return new(true, L("Merenja su uvezena i prognoza je ponovo izračunata"));
    }

    /// <summary>The last weeks of what is known, which also shows how to fill the file in.</summary>
    public async Task<byte[]> ExportAsync()
    {
        var engine = host.Current;
        var (scope, from) = (engine.Scope, DateOnly.FromDateTime(engine.Snapshot.Time).AddDays(-ExportedDays));
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.LoadDays.AsNoTracking().Where(r => r.Scope == scope && r.Day >= from).OrderBy(r => r.Feeder).ThenBy(r => r.Day).ToListAsync();
        var temperatures = await db.Temperatures.AsNoTracking().Where(t => t.Day >= from).ToDictionaryAsync(t => t.Day, t => t.Celsius);
        return ExcelDemand.Export(new([.. rows.Select(r => new DemandLine(0, r.Feeder, r.ToDay()))], temperatures));
    }

    private static CommandResult Denied => new(false, L("Nemaš pravo na ovu izmenu ili je prijava istekla"));

    private static Dictionary<string, string> Identifiers(GridEngine engine) => engine.Model.Feeders.ToDictionary(f => f.Id, f => f.Id, StringComparer.OrdinalIgnoreCase);

    private static async Task<Dictionary<(string, DateOnly), LoadDayRow>> ExistingAsync(DmsDb db, string scope, DemandFile file, bool tracked)
    {
        if (file.Days.Count == 0) return [];
        var (from, to) = (file.Days.Min(l => l.Day.Day), file.Days.Max(l => l.Day.Day));
        var rows = db.LoadDays.Where(r => r.Scope == scope && r.Day >= from && r.Day <= to);
        return await (tracked ? rows : rows.AsNoTracking()).ToDictionaryAsync(r => (r.Feeder, r.Day));
    }
}
