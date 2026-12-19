using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="KeyCustomers">Names of the important customers by station, to show why a feeder is kept.</param>
public sealed record ShedView(ShedPlan Plan, IReadOnlyDictionary<string, string> KeyCustomers, bool Live);

/// <summary>For the page of load reduction.</summary>
public sealed class LoadSheddingDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkFeed feed)
{
    /// <summary>Requests of the transmission operator: open ones first, then the last closed ones.</summary>
    public async Task<IReadOnlyList<ShedRequestRow>> RequestsAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        var open = await db.ShedRequests.AsNoTracking().Where(r => r.Status == ShedStatus.Waiting || r.Status == ShedStatus.Accepted || r.Status == ShedStatus.Running)
            .OrderBy(r => r.From).ToListAsync();
        var closed = await db.ShedRequests.AsNoTracking().Where(r => r.Status != ShedStatus.Waiting && r.Status != ShedStatus.Accepted && r.Status != ShedStatus.Running)
            .OrderByDescending(r => r.Id).Take(10).ToListAsync();
        return [.. open, .. closed];
    }

    /// <summary>Fixes the blocks for the request; from then on they take turns by themselves.</summary>
    public async Task<CommandResult> AcceptAsync(int id)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? L("Zahtev prihvata dispečer na dužnosti."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ShedRequests.FindAsync(id) is not { Status: ShedStatus.Waiting } row) return new(false, L("Zahtev više ne čeka potvrdu."));
        if (await db.ShedRequests.AnyAsync(r => r.Id != id && (r.Status == ShedStatus.Accepted || r.Status == ShedStatus.Running)))
            return new(false, L("Već je prihvaćen drugi zahtev. Dva zahteva bi isključivala iste izvode; prvo završi ili prekini onaj."));
        var key = (await db.KeyCustomers.AsNoTracking().Select(k => k.Station).ToListAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hours = Math.Max(1, (int)Math.Ceiling((row.Until - row.From).TotalHours));
        var plan = await Task.Run(() => engine.PlanLoadShedding(row.Mw * 1000, key, hours, row.SlotMinutes));
        if (plan.Blocks.Count == 0) return new(false, plan.Shortfall ?? L("Nema izvoda koji smeju da se isključe."));
        (row.Status, row.Blocks, row.DecidedBy, row.DecidedAt) = (ShedStatus.Accepted, ShedRequests.Serialize(plan.Blocks), user.UserName, DateTime.UtcNow);
        if (plan.Shortfall is { } shortfall) row.Note = shortfall;
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Prihvaćen zahtev za redukciju {row.Reference} ({row.Mw:N1} MW), blokova {plan.Blocks.Count}"));
        await ShedRequests.StepAsync(db, engine, host.Audit);
        feed.Notify();
        return new(true, L($"Zahtev {row.Reference} je prihvaćen: blokova {plan.Blocks.Count}, najslabiji {plan.ReachedKw / 1000:N2} MW. Blokovi se smenjuju sami.")
            + (plan.Shortfall is null ? "" : $" {plan.Shortfall}"));
    }

    public async Task<CommandResult> RefuseAsync(int id, string? why)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? L("Zahtev odbija dispečer na dužnosti."));
        if (string.IsNullOrWhiteSpace(why)) return new(false, L("Upiši zašto se zahtev odbija; to vidi i operator prenosnog sistema."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ShedRequests.FindAsync(id) is not { Status: ShedStatus.Waiting } row) return new(false, L("Zahtev više ne čeka potvrdu."));
        (row.Status, row.DecidedBy, row.DecidedAt, row.EndedAt, row.Note) = (ShedStatus.Refused, user.UserName, DateTime.UtcNow, DateTime.UtcNow, why.Trim()[..Math.Min(why.Trim().Length, 2000)]);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Odbijen zahtev za redukciju {row.Reference}: {row.Note}"));
        feed.Notify();
        return new(true, L($"Zahtev {row.Reference} je odbijen."));
    }

    /// <summary>The dispatcher ends it early: the block that is off goes back on.</summary>
    public async Task<CommandResult> StopAsync(int id)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? L("Redukciju prekida dispečer na dužnosti."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ShedRequests.FindAsync(id) is not { Status: ShedStatus.Accepted or ShedStatus.Running } row) return new(false, L("Zahtev nije u toku."));
        var problems = ShedRequests.Finish(row, engine, ShedStatus.Cancelled, L($"Prekinuo {user.UserName}."));
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Prekinuta redukcija {row.Reference}") + (problems.Count > 0 ? $". {string.Join(" ", problems)}" : ""));
        feed.Notify();
        return new(problems.Count == 0, problems.Count == 0 ? L($"Redukcija {row.Reference} je prekinuta, izvodi su ponovo uključeni.") : string.Join(" ", problems));
    }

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
        if (allowed is not { } user) return new(false, refusal ?? L("Izvode isključuje dispečer na dužnosti."));
        var done = 0;
        foreach (var f in block.Feeders)
        {
            if (engine.Snapshot.Closed[f.HeadSwitch] != off) continue;
            var result = engine.Operate(f.HeadSwitch, !off, user.UserName!);
            if (!result.Ok) return new(false, L($"Izvod {f.Id}: {result.Message}") + (done > 0 ? L($" Pre toga {(off ? L("isključeno") : L("uključeno"))} izvoda: {done}.") : ""));
            done++;
        }
        host.Audit(user.UserName!, L($"Redukcija potrošnje: blok {block.Number} {(off ? L("isključen") : L("ponovo uključen"))} ({string.Join(", ", block.Feeders.Select(f => f.Id))})"));
        return new(true, done == 0 ? L($"Blok {block.Number} je već {(off ? L("isključen") : L("uključen"))}.") : L($"Blok {block.Number}: {(off ? L("isključeno") : L("uključeno"))} izvoda {done}."));
    }
}
