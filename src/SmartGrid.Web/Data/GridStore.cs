using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Web.Data;

/// <summary>Loads and saves the engine.</summary>
public sealed class GridStore(IDbContextFactory<DmsDb> factory, ILogger<GridStore> logger)
{
    private const int RecentEvents = 500;

    public static GridModel ReadModel(NetworkRow row) => JsonSerializer.Deserialize<GridModel>(row.Json)
        ?? throw new InvalidDataException($"The saved network {row.Id} is empty.");

    public static ScadaConfig? ReadSignals(ScadaRow? row) => row?.Json is { } json ? JsonSerializer.Deserialize<ScadaConfig>(json) : null;

    /// <summary>Grid time has no zone, otherwise a saved state would shift with the server's settings.</summary>
    public static DateTime Now => DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified);

    /// <summary>Continues where the application stopped: the same network in the same mode of operation.</summary>
    public GridWorld Load()
    {
        using var db = factory.CreateDbContext();
        // The network activated last, or the built-in sample.
        var network = db.Networks.AsNoTracking().FirstOrDefault(n => n.Active) is { } row ? ReadModel(row) : SampleGrid.Create();
        var scada = db.Scada.AsNoTracking().FirstOrDefault();
        FieldMap? map = null;
        if (scada is { Mode: not OperatingMode.Simulation })
        {
            var trial = scada.Mode == OperatingMode.Trial;
            (map, var problems) = FieldMap.Create(ReadSignals(scada) ?? ScadaConfig.Propose(network), network, trial);
            if (map is null) throw new InvalidDataException("The list of signals does not fit the network: " + string.Join(" ", problems.Where(p => p.Error).Take(3).Select(p => p.Text)));
        }
        var (world, refusal) = Open(network, map);
        return world ?? throw new InvalidDataException(refusal);
    }

    /// <summary>
    /// Continues from the saved state of this mode, or starts anew when there is none. An unreadable state
    /// stops the start on purpose: silently forgetting switch positions and operation bans would be worse
    /// than not starting.
    /// </summary>
    /// <returns>No world when the saved state cannot be taken over, with the reason.</returns>
    public (GridWorld? World, string? Refusal) Open(GridModel network, FieldMap? map)
    {
        var model = map?.Model ?? network;
        var setup = map?.Setup;
        using var db = factory.CreateDbContext();
        var fingerprint = EngineState.Fingerprint(model);
        var key = EngineState.KeyOf(map is not null, setup?.Trial ?? false, fingerprint);
        if (db.States.AsNoTracking().FirstOrDefault(s => s.ModelFingerprint == key) is not { } row) return (New(), null);

        var state = JsonSerializer.Deserialize<EngineState>(row.Json) ?? throw new InvalidDataException("The saved grid state is empty.");
        if (state.ModelFingerprint == fingerprint)
        {
            logger.LogInformation("Grid state from {SavedAt:u} restored", row.SavedAt);
            return (new(Restore(db, model, state, setup), network, map), null);
        }
        if (setup!.Trial) return (New(), null); // nothing in a trial is worth keeping

        // The real network is still the same one, only its model or the list of signals has changed.
        var old = JsonSerializer.Deserialize<GridModel>(row.ModelJson ?? throw new InvalidDataException("The network of the saved state is missing."))!;
        var blockers = NetworkChange.Plan(old, state, model).Blockers;
        if (blockers.Count > 0)
            return (null, $"Poslednje stanje rada sa opremom pripada mreži „{old.Name}“ i ne može da se prenese na ovu. {string.Join(" ", blockers)}");
        var engine = Restore(db, old, state, LiveSetup.Disconnected(old, trial: false));
        engine.Retire();
        return (new(engine.ContinueWith(model, "Sistem", Random.Shared.Next(), setup), network, map), null);

        GridWorld New()
        {
            logger.LogInformation("No saved state for this mode of operation, starting anew");
            return new(new GridEngine(model, Now, Random.Shared.Next(), live: setup), network, map);
        }
    }

    private static GridEngine Restore(DmsDb db, GridModel model, EngineState state, LiveSetup? setup)
    {
        var (key, from) = (state.HistoryKey, state.Time.AddHours(-24));
        var history = db.History.AsNoTracking()
            .Where(h => h.ModelFingerprint == key && h.Time >= from && h.Time <= state.Time)
            .OrderBy(h => h.Id).AsEnumerable()
            .Select(h => new HistoryPoint(h.Time, h.DemandKw, h.PvKw, h.SupplyKw, h.LossesKw, h.MinVoltagePu, h.MaxVoltagePu, h.FeederKw))
            .ToList();
        var mode = ModeOf(state);
        var events = db.Events.AsNoTracking().Where(e => e.Mode == mode).OrderByDescending(e => e.Id).Take(RecentEvents).AsEnumerable()
            .Select(e => new GridEvent(e.Time, e.Source, e.Text, e.Severity, e.RecordedAt)).ToList();
        return GridEngine.Restore(model, state, history, events, Random.Shared.Next(), setup, Now);
    }

    private static OperatingMode ModeOf(EngineState state) =>
        !state.Live ? OperatingMode.Simulation : state.Trial ? OperatingMode.Trial : OperatingMode.Live;

    /// <summary>Writes state, events and trends in one transaction, so they can never disagree.</summary>
    public async Task SaveAsync(SaveBatch batch, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        await AddAsync(db, batch, cancel);
        await db.SaveChangesAsync(cancel);
    }

    /// <summary>Saves the end of the old engine, the start of the new one and the choice that led to it together or not at all.</summary>
    public async Task SaveHandoverAsync(GridEngine old, GridEngine next, Func<DmsDb, Task> recordChoice)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await recordChoice(db);

        var (last, first) = (old.PrepareSave(), next.PrepareSave());
        await AddAsync(db, last, default);
        await db.SaveChangesAsync();
        // This network may have been active before; its trends for the day simulated now would be doubled.
        if (first.History.Count > 0)
        {
            var (key, from) = (first.State.HistoryKey, first.History[0].Time);
            await db.History.Where(h => h.ModelFingerprint == key && h.Time >= from).ExecuteDeleteAsync();
        }
        await AddAsync(db, first, default);
        if (next.IsLive) (await db.States.FindAsync(first.State.Key))!.ModelJson = JsonSerializer.Serialize(next.Model);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        old.ConfirmSaved(last);
        next.ConfirmSaved(first);
    }

    private static async Task AddAsync(DmsDb db, SaveBatch batch, CancellationToken cancel)
    {
        var key = batch.State.Key;
        var row = await db.States.FindAsync([key], cancel);
        if (row is null) db.States.Add(row = new StateRow { ModelFingerprint = key });
        row.SavedAt = DateTime.UtcNow;
        row.Json = JsonSerializer.Serialize(batch.State);

        db.Events.AddRange(batch.Events.Select(e => new EventRow
        {
            Time = e.Time, RecordedAt = e.RecordedAt, Source = e.Source, Text = e.Text, Severity = e.Severity, Mode = ModeOf(batch.State),
        }));
        db.History.AddRange(batch.History.Select(h => new HistoryRow
        {
            ModelFingerprint = batch.State.HistoryKey, Time = h.Time, DemandKw = h.DemandKw, PvKw = h.PvKw, SupplyKw = h.SupplyKw,
            LossesKw = h.LossesKw, MinVoltagePu = h.MinVoltagePu, MaxVoltagePu = h.MaxVoltagePu, FeederKw = h.FeederKw,
        }));
    }
}

/// <summary>Lets the screens warn operators when saving does not work.</summary>
public sealed class PersistenceHealth
{
    public DateTime? FailingSince { get; private set; }

    public void Succeeded() => FailingSince = null;
    public void Failed() => FailingSince ??= DateTime.Now;
}

/// <summary>Saves at once after a command or grid event, otherwise every few seconds.</summary>
public sealed class GridPersistence(GridHost host, GridStore store, PersistenceHealth health, ILogger<GridPersistence> logger)
    : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Poll);
        (GridEngine? Engine, long Revision) saved = default;
        var nextIdleSave = DateTime.UtcNow;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var current = (host.Current, host.Current.Revision);
            if (current == saved && DateTime.UtcNow < nextIdleSave) continue;
            // Not cancellable: a save cut off after its commit would be repeated and duplicate the journal.
            if (await TrySaveAsync(CancellationToken.None))
            {
                saved = current;
                nextIdleSave = DateTime.UtcNow + Idle;
            }
            else
            {
                await Task.Delay(RetryAfter, stoppingToken);
            }
        }
    }

    private readonly Lock _stopGate = new();
    private Task? _stopping;

    // A host may ask twice. Both callers wait for the same last save.
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_stopGate) return _stopping ??= StopAndSaveAsync(cancellationToken);
    }

    private async Task StopAndSaveAsync(CancellationToken cancel)
    {
        await base.StopAsync(cancel);
        await TrySaveAsync(cancel);
    }

    private async Task<bool> TrySaveAsync(CancellationToken cancel)
    {
        await host.SaveGate.WaitAsync(cancel);
        try
        {
            var engine = host.Current;
            var batch = engine.PrepareSave();
            await store.SaveAsync(batch, cancel);
            engine.ConfirmSaved(batch);
            health.Succeeded();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Saving the grid state failed, entries stay queued");
            health.Failed();
            return false;
        }
        finally
        {
            host.SaveGate.Release();
        }
    }
}
