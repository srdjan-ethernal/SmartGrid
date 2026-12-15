using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record SignalListInfo(ScadaConfig Config, string FileName, DateTime ImportedAt, string ImportedBy);

/// <summary>Mode of operation and the list of signals. Every method checks that the caller is an administrator.</summary>
public sealed class ScadaAdministration(AccessGuard guard, GridHost host, GridStore store, GridHandover handover, ScadaService service,
    IDbContextFactory<DmsDb> factory)
{
    private static readonly CommandResult Denied = new(false, "Samo administrator može da menja vezu sa opremom.");

    public async Task<SignalListInfo?> ListAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Scada.AsNoTracking().FirstOrDefaultAsync();
        return GridStore.ReadSignals(row) is { } config ? new(config, row!.FileName, row.ImportedAt, row.ImportedBy) : null;
    }

    /// <summary>Checks a list against the active network.</summary>
    public IReadOnlyList<ScadaProblem> Check(ScadaConfig config, bool trial) => FieldMap.Create(config, host.World.Network, trial, store.ReadOnly, store.Gated(trial)).Problems;

    /// <summary>Takes a new list into use. While the system works with equipment it connects again right away.</summary>
    public async Task<CommandResult> ImportAsync(ScadaConfig config, string fileName)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        var user = admin.UserName!;
        async Task RecordAsync(DmsDb db)
        {
            var row = await RowAsync(db);
            (row.Json, row.FileName, row.ImportedAt, row.ImportedBy) = (JsonSerializer.Serialize(config), fileName, DateTime.UtcNow, user);
        }

        if (host.World.Mode == OperatingMode.Simulation)
        {
            if (Check(config, trial: true).FirstOrDefault(p => p.Error) is { } error) return new(false, error.Text);
            await using (var db = await factory.CreateDbContextAsync())
            {
                await RecordAsync(db);
                await db.SaveChangesAsync();
            }
            host.Audit(user, $"Uvezen spisak signala {fileName}: {config.Signals.Count} signala");
            return new(true, "Spisak signala je sačuvan");
        }
        return await handover.RunAsync(current =>
        {
            if (current.Map is null) return (null, "Režim rada je upravo promenjen. Pokušaj ponovo.");
            var (map, problems) = FieldMap.Create(config, current.Network, current.Map.Setup.Trial, store.ReadOnly, store.Gated(current.Map.Setup.Trial));
            if (map is null) return (null, problems.First(p => p.Error).Text);
            var blockers = NetworkChange.Plan(current.Engine.Model, current.Engine.PrepareSave().State, map.Model).Blockers;
            if (blockers.Count > 0) return (null, string.Join(" ", blockers));
            var engine = current.Engine.ContinueWith(map.Model, user, Random.Shared.Next(), map.Setup);
            engine.Audit(user, $"Uvezen spisak signala {fileName}: {config.Signals.Count} signala");
            return (new(engine, current.Network, map), null);
        }, RecordAsync, "Spisak signala je promenjen, veze se ponovo uspostavljaju");
    }

    public async Task<CommandResult> SetModeAsync(OperatingMode mode)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        var config = (await ListAsync())?.Config;
        return await handover.RunAsync(current =>
        {
            if (current.Mode == mode) return (null, "Sistem već radi u ovom režimu.");
            var state = current.Engine.PrepareSave().State;
            if (state.Pending.Count > 0) return (null, "Čeka se potvrda komande sa opreme.");
            if (state.AllPlans.Any(p => p.Status == PlanStatus.Executing)) return (null, "Plan manipulacija se izvršava. Sačekaj kraj ili ga prekini.");

            FieldMap? map = null;
            if (mode != OperatingMode.Simulation)
            {
                var trial = mode == OperatingMode.Trial;
                if (config is null && !trial) return (null, "Prvo uvezi spisak signala.");
                (map, var problems) = FieldMap.Create(config ?? ScadaConfig.Propose(current.Network), current.Network, trial, store.ReadOnly, store.Gated(trial));
                if (map is null) return (null, string.Join(" ", problems.Where(p => p.Error).Take(3).Select(p => p.Text)));
            }
            var (next, refusal) = store.Open(current.Network, map);
            if (next is null) return (null, refusal);
            // Whoever starts the work must decide again whether the system may operate the equipment.
            if (next.Engine.IsLive) next.Engine.SetControl(false, admin.UserName!);
            current.Engine.Audit(admin.UserName!, $"Kraj režima: {Name(current.Mode)}");
            next.Engine.Audit(admin.UserName!, $"Početak režima: {Name(mode)}");
            return (next, null);
        }, async db => (await RowAsync(db)).Mode = mode, $"Uključen je režim: {Name(mode)}");
    }

    /// <summary>Something happens to the simulated equipment, unknown to the control system.</summary>
    public async Task<CommandResult> DisturbAsync(Func<FieldSimulator, CommandResult> action)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return Denied;
        return service.Session?.Simulator is { } simulator ? action(simulator) : new(false, "Simulator opreme ne radi.");
    }

    public static string Name(OperatingMode mode) => mode switch
    {
        OperatingMode.Live => "Rad sa opremom",
        OperatingMode.Trial => "Proba sa simulatorom opreme",
        _ => "Simulacija",
    };

    private static async Task<ScadaRow> RowAsync(DmsDb db)
    {
        if (await db.Scada.FirstOrDefaultAsync() is { } row) return row;
        return db.Scada.Add(new ScadaRow()).Entity;
    }
}
