using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="KeyCustomers">Names of the important customers by station, to show why a feeder is kept.</param>
public sealed record ShedView(ShedPlan Plan, IReadOnlyDictionary<string, string> KeyCustomers, bool Live);

/// <summary>For the page of load reduction.</summary>
public sealed class LoadSheddingDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<ShedView?> PlanAsync(double wantedMw, int hours, int slotMinutes)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var key = (await db.KeyCustomers.AsNoTracking().Select(k => new { k.Station, k.Name }).ToListAsync())
            .GroupBy(k => k.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(k => k.Name).Distinct()), StringComparer.OrdinalIgnoreCase);
        var plan = await Task.Run(() => engine.PlanLoadShedding(wantedMw * 1000, key.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), hours, slotMinutes));
        return new(plan, key, engine.IsLive);
    }

    /// <summary>Opens or closes the head breakers of a block, one after the other; stops at the first that is refused.</summary>
    public async Task<CommandResult> SwitchAsync(ShedBlock block, bool off)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? "Izvode isključuje dispečer na dužnosti.");
        var done = 0;
        foreach (var f in block.Feeders)
        {
            if (engine.Snapshot.Closed[f.HeadSwitch] != off) continue;
            var result = engine.Operate(f.HeadSwitch, !off, user.UserName!);
            if (!result.Ok) return new(false, $"Izvod {f.Id}: {result.Message}" + (done > 0 ? $" Pre toga {(off ? "isključeno" : "uključeno")} izvoda: {done}." : ""));
            done++;
        }
        host.Audit(user.UserName!, $"Redukcija potrošnje: blok {block.Number} {(off ? "isključen" : "ponovo uključen")} ({string.Join(", ", block.Feeders.Select(f => f.Id))})");
        return new(true, done == 0 ? $"Blok {block.Number} je već {(off ? "isključen" : "uključen")}." : $"Blok {block.Number}: {(off ? "isključeno" : "uključeno")} izvoda {done}.");
    }
}
