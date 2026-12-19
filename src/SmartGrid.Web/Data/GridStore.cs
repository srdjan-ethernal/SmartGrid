using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Web.Data;

/// <summary>Loads and saves the engine.</summary>
/// <param name="lease">With a pair of servers, only the one that controls the region may record commands and save.</param>
/// <param name="seal">Seals the journal entries as they are written.</param>
/// <param name="scada">With <see cref="ScadaOptions.ReadOnly"/> the equipment is only watched, whatever the saved mode.</param>
public sealed class GridStore(IDbContextFactory<DmsDb> factory, ILogger<GridStore> logger, ControlLease? lease = null, Security.JournalSeal? seal = null,
    ScadaOptions? scada = null)
{
    private const int RecentEvents = 500;

    public static GridModel ReadModel(NetworkRow row) => JsonSerializer.Deserialize<GridModel>(row.Json)
        ?? throw new InvalidDataException($"The saved network {row.Id} is empty.");

    public static ScadaConfig? ReadSignals(ScadaRow? row) => row?.Json is { } json ? JsonSerializer.Deserialize<ScadaConfig>(json) : null;

    public bool ReadOnly => scada?.ReadOnly == true;

    /// <summary>See <see cref="LiveSetup.Gated"/>. Without options, as in some tests, there is no step-by-step rollout.</summary>
    public bool Gated(bool trial) => scada?.Gated(trial) == true;

    /// <summary>Tells the engine what it may do with the equipment, from the records of the rollout.</summary>
    public void ApplyRollout(GridWorld world)
    {
        if (world.Map is not { Setup.Gated: true }) return;
        using var db = factory.CreateDbContext();
        world.Engine.SetRollout(RolloutRules.Read(db, world));
    }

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
            (map, var problems) = FieldMap.Create(ReadSignals(scada) ?? ScadaConfig.Propose(network), network, trial, ReadOnly, Gated(trial));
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
            return (null, L($"Poslednje stanje rada sa opremom pripada mreži „{old.Name}“ i ne može da se prenese na ovu. {string.Join(" ", blockers)}"));
        var engine = Restore(db, old, state, LiveSetup.Disconnected(old, trial: false));
        engine.Retire();
        return (new(engine.ContinueWith(model, "Sistem", Random.Shared.Next(), setup), network, map), null);

        GridWorld New()
        {
            // Whatever was sent before belongs to a state that nobody continues.
            if (setup is not null)
            {
                var (mode, ended) = (setup.Trial ? OperatingMode.Trial : OperatingMode.Live, DateTime.UtcNow);
                db.Commands.Where(c => c.Mode == mode && c.EndedAt == null).ExecuteUpdate(u => u.SetProperty(c => c.EndedAt, ended));
            }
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
            .Select(h => new HistoryPoint(h.Time, h.DemandKw, h.PvKw, h.SupplyKw, h.LossesKw, h.MinVoltagePu, h.MaxVoltagePu, h.FeederKw) { FeederLossesKw = h.FeederLossesKw })
            .ToList();
        var mode = ModeOf(state);
        var events = db.Events.AsNoTracking().Where(e => e.Mode == mode).OrderByDescending(e => e.Id).Take(RecentEvents).AsEnumerable()
            .Select(e => new GridEvent(e.Time, e.Source, e.Text, e.Severity, e.RecordedAt)).ToList();
        return GridEngine.Restore(model, WithSentCommands(db, model, state, mode), history, events, Random.Shared.Next(), setup, Now);
    }

    /// <summary>Commands sent after the state was saved for the last time. Their outcome is not known either.</summary>
    private static EngineState WithSentCommands(DmsDb db, GridModel model, EngineState state, OperatingMode mode)
    {
        if (!state.Live) return state;
        var sent = db.Commands.AsNoTracking().Where(c => c.Mode == mode && c.EndedAt == null).OrderBy(c => c.Id).AsEnumerable()
            .Where(c => state.Pending.All(p => p.Id != c.CommandId))
            .Select(c => new PendingCommand(c.CommandId, model.FindSwitch(c.Switch), c.Close, c.Time, c.User, c.PlanId, c.Step))
            .Where(c => c.Switch >= 0).ToList();
        return sent.Count == 0 ? state : state with { Pending = [.. state.Pending, .. sent], NextId = Math.Max(state.NextId, sent.Max(c => c.Id) + 1) };
    }

    /// <summary>Must succeed before the command may be sent.</summary>
    public async Task RecordCommandAsync(GridWorld world, PendingCommand command, CancellationToken cancel)
    {
        // The other location may already be in control. Watching goes on, but nothing may be sent to the equipment.
        if (lease is { } right && !right.Confirmed()) throw new LeaseLostException();
        await using var db = await factory.CreateDbContextAsync(cancel);
        await using var transaction = lease is null ? null : await db.Database.BeginTransactionAsync(cancel);
        if (lease is not null) await lease.FenceAsync(db, cancel);
        db.Commands.Add(new CommandRow
        {
            Mode = world.Mode, CommandId = command.Id, Switch = world.Engine.Model.SwitchId(command.Switch), Close = command.Close,
            User = command.User, PlanId = command.PlanId, Step = command.Step, Time = command.SentAt, RecordedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(cancel);
        if (transaction is not null) await transaction.CommitAsync(cancel);
    }

    private static Task EndCommandsAsync(DmsDb db, EngineState state, CancellationToken cancel)
    {
        if (!state.Live) return Task.CompletedTask;
        var (mode, pending, ended) = (ModeOf(state), state.Pending.Select(p => p.Id).ToList(), DateTime.UtcNow);
        // Commands newer than this state are not in it, which says nothing about their outcome.
        return db.Commands.Where(c => c.Mode == mode && c.EndedAt == null && c.CommandId < state.NextId && !pending.Contains(c.CommandId))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.EndedAt, ended), cancel);
    }

    private static OperatingMode ModeOf(EngineState state) =>
        !state.Live ? OperatingMode.Simulation : state.Trial ? OperatingMode.Trial : OperatingMode.Live;

    /// <summary>Writes state, events and trends in one transaction, so they can never disagree.</summary>
    public async Task SaveAsync(SaveBatch batch, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        await using var transaction = await db.Database.BeginTransactionAsync(cancel);
        if (lease is not null) await lease.FenceAsync(db, cancel);
        await AddAsync(db, batch, seal, cancel);
        await db.SaveChangesAsync(cancel);
        await AttachCallsAsync(db, batch, cancel);
        await transaction.CommitAsync(cancel);
    }

    /// <summary>Customers often call before the outage has been written down.</summary>
    private static async Task AttachCallsAsync(DmsDb db, SaveBatch batch, CancellationToken cancel)
    {
        var scope = batch.State.Scope;
        foreach (var outage in batch.Outages.Where(o => o.EndedAt is null))
        {
            var stations = outage.Stations.Where(s => s.To is null).Select(s => s.Station).ToList();
            var id = await db.Outages.Where(o => o.Key == outage.Id).Select(o => o.Id).FirstAsync(cancel);
            await db.Calls.Where(c => c.Scope == scope && c.ClosedAt == null && c.OutageId == null && c.Kind == CallKind.NoSupply && stations.Contains(c.Station))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.OutageId, id), cancel);
        }
    }

    /// <summary>Saves the end of the old engine, the start of the new one and the choice that led to it together or not at all.</summary>
    public async Task SaveHandoverAsync(GridEngine old, GridEngine next, Func<DmsDb, Task> recordChoice)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (lease is not null) await lease.FenceAsync(db, default);
        await recordChoice(db);

        var (last, first) = (old.PrepareSave(), next.PrepareSave());
        await AddAsync(db, last, seal, default);
        await db.SaveChangesAsync();
        await CarryRecordsAsync(db, old.Model, last.State, next.Model, first.State);
        // This network may have been active before; its trends for the day simulated now would be doubled.
        if (first.History.Count > 0)
        {
            var (key, from) = (first.State.HistoryKey, first.History[0].Time);
            await db.History.Where(h => h.ModelFingerprint == key && h.Time >= from).ExecuteDeleteAsync();
        }
        await AddAsync(db, first, seal, default);
        if (next.IsLive) (await db.States.FindAsync(first.State.Key))!.ModelJson = JsonSerializer.Serialize(next.Model);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        old.ConfirmSaved(last);
        next.ConfirmSaved(first);
    }

    /// <summary>Outages, calls, orders and equipment follow a network that got another name. Those of a different network stay behind.</summary>
    private static async Task CarryRecordsAsync(DmsDb db, GridModel from, EngineState last, GridModel to, EngineState first)
    {
        var (old, scope) = (last.Scope, first.Scope);
        if (old == scope || last.Live || first.Live) return;
        if (NetworkChange.Plan(from, last, to).SameNetwork)
        {
            await db.Outages.Where(o => o.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(o => o.Scope, scope));
            await db.Curtailments.Where(c => c.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(c => c.Scope, scope));
            await db.Calls.Where(c => c.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(c => c.Scope, scope));
            await LoadRecords.CarryAsync(db, old, scope);
            await db.Orders.Where(o => o.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(o => o.Scope, scope));
            // A network of this name may have been used before. Its equipment stays, but gives up the inventory numbers.
            await db.Assets.Where(a => a.Scope == scope && db.Assets.Any(b => b.Scope == old && b.Code == a.Code))
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Code, a => a.Code + " #" + a.Id).SetProperty(a => a.Status, AssetStatus.Retired));
            await db.Assets.Where(a => a.Scope == old).ExecuteUpdateAsync(u => u.SetProperty(a => a.Scope, scope));
            db.ChangeTracker.Clear();
        }
        else
        {
            await CloseLostAsync(db, old, [], last.Time, default);
            await CloseLostLimitsAsync(db, old, [], last.Time, default);
        }
    }

    /// <summary>Ends records of outages that no engine follows any more, otherwise they would last for ever.</summary>
    private static async Task CloseLostAsync(DmsDb db, string scope, IReadOnlyCollection<Guid> followed, DateTime time, CancellationToken cancel)
    {
        var lost = await db.Outages.Include(o => o.Stations)
            .Where(o => o.Scope == scope && o.EndedAt == null && o.Origin != OutageOrigin.Reported && !followed.Contains(o.Key)).ToListAsync(cancel);
        foreach (var outage in lost)
        {
            foreach (var s in outage.Stations.Where(s => s.To is null)) s.To = s.From > time ? s.From : time;
            outage.EndedAt = outage.Stations.Max(s => s.To) ?? outage.StartedAt;
            outage.Note = (outage.Note + L(" Praćenje je prestalo zbog promene mreže, pa stvarni kraj nije zabeležen.")).Trim();
        }
    }

    private static async Task SaveLimitsAsync(DmsDb db, SaveBatch batch, CancellationToken cancel)
    {
        foreach (var c in batch.Curtailments)
        {
            var row = await db.Curtailments.FirstOrDefaultAsync(x => x.Key == c.Id, cancel);
            if (row is null) db.Curtailments.Add(row = new CurtailmentRow { Key = c.Id });
            (row.Scope, row.Plant, row.Name, row.Kw, row.Percent, row.Disconnected) = (batch.State.Scope, c.Plant, c.Name, c.Kw, c.Percent, c.Disconnected);
            (row.Reason, row.User, row.StartedAt, row.EndedAt, row.EnergyKwh, row.PlanId) = (c.Reason, c.User, c.StartedAt, c.EndedAt, c.EnergyKwh, c.Plan);
        }
        await CloseLostLimitsAsync(db, batch.State.Scope, [.. (batch.State.Curtailments ?? []).Select(c => c.Id)], batch.State.Time, cancel);
    }

    private static async Task CloseLostLimitsAsync(DmsDb db, string scope, IReadOnlyCollection<Guid> followed, DateTime time, CancellationToken cancel)
    {
        foreach (var row in await db.Curtailments.Where(c => c.Scope == scope && c.EndedAt == null && !followed.Contains(c.Key)).ToListAsync(cancel))
            if (row.EndedAt is null) row.EndedAt = row.StartedAt > time ? row.StartedAt : time;
    }

    private static async Task SaveOutagesAsync(DmsDb db, SaveBatch batch, CancellationToken cancel)
    {
        foreach (var outage in batch.Outages)
        {
            var row = await db.Outages.Include(o => o.Stations).FirstOrDefaultAsync(o => o.Key == outage.Id, cancel);
            if (row is null)
            {
                db.Outages.Add(row = new OutageRow { Key = outage.Id });
                if (outage.Origin == OutageOrigin.Switching && await PlannedWork.FindAsync(db, batch.State, outage, cancel) is { } order)
                    (row.Cause, row.PlannedOrderId) = (OutageCause.Planned, order);
            }
            (row.Scope, row.Origin, row.Device, row.Feeder, row.Section) = (batch.State.Scope, outage.Origin, outage.Device, outage.Feeder, outage.Section);
            (row.StartedAt, row.EndedAt, row.RepairedAt, row.EnergyKwh) = (outage.StartedAt, outage.EndedAt, outage.RepairedAt, outage.EnergyKwh);
            var stations = row.Stations.ToDictionary(s => s.Position);
            for (var i = 0; i < outage.Stations.Count; i++)
            {
                var s = outage.Stations[i];
                if (!stations.TryGetValue(i, out var station)) row.Stations.Add(station = new InterruptionRow { Position = i });
                (station.Station, station.Name, station.Customers, station.From, station.To) = (s.Station, s.Name, s.Customers, s.From, s.To);
            }
        }
        await CloseLostAsync(db, batch.State.Scope, [.. (batch.State.Outages ?? []).Select(o => o.Id)], batch.State.Time, cancel);
    }

    private static async Task AddAsync(DmsDb db, SaveBatch batch, Security.JournalSeal? seal, CancellationToken cancel)
    {
        await SaveOutagesAsync(db, batch, cancel);
        await SaveLimitsAsync(db, batch, cancel);
        await LoadRecords.SaveAsync(db, batch, cancel);
        await EndCommandsAsync(db, batch.State, cancel);
        var key = batch.State.Key;
        var row = await db.States.FindAsync([key], cancel);
        if (row is null) db.States.Add(row = new StateRow { ModelFingerprint = key });
        row.SavedAt = DateTime.UtcNow;
        row.Json = JsonSerializer.Serialize(batch.State);

        List<EventRow> events = [.. batch.Events.Select(e => new EventRow
        {
            Time = e.Time, RecordedAt = e.RecordedAt, Source = e.Source, Text = e.Text, Severity = e.Severity, Mode = ModeOf(batch.State),
        })];
        if (seal is not null) await seal.SealAsync(db, events, cancel);
        db.Events.AddRange(events);
        db.History.AddRange(batch.History.Select(h => new HistoryRow
        {
            ModelFingerprint = batch.State.HistoryKey, Time = h.Time, DemandKw = h.DemandKw, PvKw = h.PvKw, SupplyKw = h.SupplyKw,
            LossesKw = h.LossesKw, MinVoltagePu = h.MinVoltagePu, MaxVoltagePu = h.MaxVoltagePu, FeederKw = h.FeederKw, FeederLossesKw = h.FeederLossesKw,
        }));
    }
}

/// <summary>Lets the screens warn operators when saving does not work.</summary>
/// <param name="lease">Only with PostgreSQL.</param>
public sealed class PersistenceHealth(ControlLease? lease = null)
{
    /// <summary>The other location may already be in control, so commands are refused.</summary>
    public bool ControlUnconfirmed => FailingSince is null && lease?.Confirmed() == false;

    public DateTime? FailingSince { get; private set; }

    public void Succeeded() => FailingSince = null;
    public void Failed()
    {
        FailingSince ??= DateTime.Now;
        // A location may only be handed over with everything saved. Otherwise this is an ordinary stop.
        if (lease is not null) lease.HandTo = null;
    }
}

/// <summary>Saves at once after a command or grid event, otherwise every few seconds.</summary>
public sealed class GridPersistence(GridHost host, GridStore store, PersistenceHealth health, WorkFeed feed, ILogger<GridPersistence> logger)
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
        // An open browser can use up all the time that the host gives for stopping. The last save has its own.
        using var limit = new CancellationTokenSource(DatabaseSetup.LastWords);
        try { await TrySaveAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            health.Failed();
            logger.LogError("The last state was not saved in time");
        }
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
            if (batch.Outages.Count > 0 || batch.Curtailments.Count > 0) feed.Notify();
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
