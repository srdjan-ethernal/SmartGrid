using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

// How long planned works really last, compared with what the customers were told.
public sealed partial class WorkOrders
{
    private const int LengthYears = 2, MostLengths = 300;

    /// <summary>Null when the announced length is right, when too little is known, or when it can no longer be changed.</summary>
    public async Task<LengthAdvice?> LengthAdviceAsync(int id)
    {
        if (await AllowedAsync() is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (await Query(db).FirstOrDefaultAsync(o => o.Id == id) is not { } order || CannotPlan(order) is not null || await LockedAsync(db, id) is not null) return null;
        var (scope, since) = (order.Scope, engine.Snapshot.Time.AddYears(-LengthYears));
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.Status == WorkPlanStatus.Completed && p.OrderId != id && p.FinishedAt >= since && p.ProgramJson != "").OrderByDescending(p => p.FinishedAt).Take(MostLengths).ToListAsync();
        var numbers = plans.Select(p => p.OrderId).ToList();
        var ends = (await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.PlannedOrderId != null && numbers.Contains(o.PlannedOrderId.Value) && o.EndedAt != null).Select(o => new { o.PlannedOrderId, o.EndedAt }).ToListAsync())
            .GroupBy(o => o.PlannedOrderId!.Value).ToDictionary(g => g.Key, g => g.Max(o => o.EndedAt!.Value));
        // The approved program holds what was announced, also when the work was extended later.
        var done = plans.Select(p => (p.Program, End: ends.TryGetValue(p.OrderId, out var end) ? end : p.FinishedAt!.Value)).Where(x => x.Program is not null).Select(x => new DoneInterruption(x.Program!.To - x.Program.From, x.End - x.Program.From));
        return WorkLengths.Of([.. done], order.PlannedTo!.Value - order.PlannedFrom!.Value);
    }

    /// <summary>Takes the advised length or keeps the present one. Both are kept as an example.</summary>
    public async Task<CommandResult> AnswerLengthAsync(int id, LengthAdvice offered, bool take)
    {
        if (await AllowedAsync() is not { } user) return OutageDesk.Denied;
        if (await LengthAdviceAsync(id) is not { } advice || advice != offered) return new(false, L("Nalog je u međuvremenu izmenjen. Pogledaj novo stanje, pa ponovi ako je i dalje potrebno."));
        if (take)
        {
            var changed = await ChangeAsync(id, async (db, order, by) =>
            {
                if (CannotPlan(order) is { } reason) return new(false, reason);
                if (await LockedAsync(db, id) is { } locked) return new(false, locked);
                order.PlannedTo = order.PlannedFrom!.Value + advice.Advised;
                return Complete(order, by, L($"Kraj radova promenjen na {Labels.Time(order.PlannedTo)}"), L("Kraj radova je promenjen"), journal: false);
            });
            if (!changed.Ok) return changed;
        }
        await using var store = await factory.CreateDbContextAsync();
        store.Proposals.Add(Proposals.Kept(engine, user, "length", $"length:{id}", L($"Nalog {id}"), L($"Predloženo trajanje radova: {Hours(advice.Advised)} umesto {Hours(advice.Announced)}"),
            new { announced = advice.Announced.TotalMinutes, advised = advice.Advised.TotalMinutes, advice.Cases, advice.Late }, take, id));
        await store.SaveChangesAsync();
        if (!take) return new(true, L("Ostaje trajanje iz naloga."));
        return await CalculateAsync(id) is { Ok: false } failed ? failed : new(true, L("Kraj radova je promenjen i program je ponovo izračunat"));
    }

    /// <summary>Whether somebody has already said that the length stays.</summary>
    public async Task<bool> LengthAnsweredAsync(int id, LengthAdvice advice)
    {
        await using var db = await factory.CreateDbContextAsync();
        var (scope, key) = (engine.Scope, $"length:{id}");
        var text = L($"Predloženo trajanje radova: {Hours(advice.Advised)} umesto {Hours(advice.Announced)}");
        return await db.Proposals.AnyAsync(p => p.Scope == scope && p.Key == key && p.Why == text);
    }

    public static string Hours(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00} h";
}
