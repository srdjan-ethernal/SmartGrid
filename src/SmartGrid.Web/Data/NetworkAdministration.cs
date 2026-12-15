using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record NetworkInfo(int Id, string Name, string FileName, DateTime ImportedAt, string ImportedBy, int Stations, bool Active);

/// <summary>Imported networks. Every method checks that the caller is an administrator.</summary>
public sealed class NetworkAdministration(AccessGuard guard, GridHost host, GridHandover handover, IDbContextFactory<DmsDb> factory)
{
    private static readonly CommandResult Denied = new(false, "Samo administrator može da menja mrežu.");

    public async Task<IReadOnlyList<NetworkInfo>> ListAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await db.Networks.AsNoTracking().OrderByDescending(n => n.Id)
            .Select(n => new NetworkInfo(n.Id, n.Name, n.FileName, n.ImportedAt, n.ImportedBy, n.Stations, n.Active)).ToListAsync();
    }

    /// <summary>What would happen if the network were activated now.</summary>
    public NetworkChange Preview(GridModel model)
    {
        var change = NetworkChange.Plan(host.Current.Model, host.Current.PrepareSave().State, model);
        return Connect(host.World, model).Refusal is { } refusal ? change with { Blockers = [.. change.Blockers, refusal] } : change;
    }

    /// <summary>Work with equipment continues only when every connected signal has its place in the new network.</summary>
    private static (FieldMap? Map, string? Refusal) Connect(GridWorld world, GridModel model)
    {
        if (world.Map is not { } old) return (null, null);
        var (map, problems) = FieldMap.Create(old.Config, model, old.Setup.Trial, old.Setup.ReadOnly, old.Setup.Gated);
        if (map is not null) return (map, null);
        var errors = problems.Where(p => p.Error).ToList();
        return (null, $"Spisak signala ne odgovara ovoj mreži ({errors.Count}): {string.Join(" ", errors.Take(3).Select(p => p.Text))} Prvo prekini rad sa opremom na strani SCADA.");
    }

    public async Task<CommandResult> ImportAsync(GridModel model, string fileName)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        return await ActivateAsync(admin.UserName!, model, db =>
        {
            db.Networks.Add(new NetworkRow
            {
                Name = model.Name, FileName = fileName, ImportedAt = DateTime.UtcNow, ImportedBy = admin.UserName!,
                Stations = model.Buses.Count(b => !b.IsSource), Json = JsonSerializer.Serialize(model), Active = true,
            });
            return Task.CompletedTask;
        });
    }

    /// <summary>Returns to a network imported earlier, or to the built-in sample when the id is null.</summary>
    public async Task<CommandResult> ActivateAsync(int? id)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        GridModel? model;
        await using (var db = await factory.CreateDbContextAsync())
            model = id is null ? SampleGrid.Create()
                : await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id) is { } row ? GridStore.ReadModel(row) : null;
        if (model is null) return new(false, "Mreža ne postoji.");
        return await ActivateAsync(admin.UserName!, model, async db =>
        {
            if (id is not null) (await db.Networks.FirstAsync(n => n.Id == id)).Active = true;
        });
    }

    private Task<CommandResult> ActivateAsync(string user, GridModel model, Func<DmsDb, Task> markActive) => handover.RunAsync(current =>
    {
        var (map, refusal) = Connect(current, model);
        refusal ??= string.Join(" ", NetworkChange.Plan(current.Engine.Model, current.Engine.PrepareSave().State, map?.Model ?? model).Blockers);
        // A new simulated network also goes through one day for its trends, which takes a moment.
        return refusal != "" ? (null, refusal) : (new(current.Engine.ContinueWith(map?.Model ?? model, user, Random.Shared.Next(), map?.Setup), model, map), null);
    }, async db =>
    {
        await db.Networks.Where(n => n.Active).ExecuteUpdateAsync(s => s.SetProperty(n => n.Active, false));
        await markActive(db);
    }, $"Aktivna je mreža {model.Name}");
}
