using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Something small that waits close to where a crew is going anyway.</summary>
/// <param name="Order">Zero for periodic work that has no order yet.</param>
/// <param name="Job">The equipment and the periodic work, when there is no order yet.</param>
public sealed record NearbyJob(int Order, (int Asset, int Plan)? Job, string Title, string Place, double Metres, TimeSpan Length, DateOnly? Due)
{
    public string Key => Order > 0 ? $"o{Order}" : $"j{Job!.Value.Asset}.{Job.Value.Plan}";
}

/// <summary>Saves a second drive: when a crew goes to a place, what else waits around it that needs no switching.</summary>
public sealed class NearbyDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkOrders orders, AssetDesk equipment, AssetReports assets)
{
    public const int WithinMetres = 2000, Shown = 5, SoonDays = 30;

    public async Task<IReadOnlyList<NearbyJob>> OfAsync(OrderRow order)
    {
        var model = engine.Model;
        if (await guard.RequireAsync(Roles.Operators) is null || order is not { IsActive: true, CrewId: not null } || model.Map is not { } map || GridElement.Find(model, order.Element) is not { } place) return [];
        var here = map.At(model, place);
        var (scope, now, own) = (engine.Scope, engine.Snapshot.Time, order.Id);
        await using var db = await factory.CreateDbContextAsync();
        var usual = await DayPlanDesk.LengthsAsync(db, engine);
        TimeSpan LengthOf(OrderKind kind) => usual.GetValueOrDefault(kind).Length is { Ticks: > 0 } known ? known : DayPlanDesk.Usual(kind);
        double? Away(string element) => GridElement.Find(model, element) is { } e ? map.Metres(here, map.At(model, e)) * CrewAdvice.RoadFactor : null;

        // What has an agreed hour waits for it, and what needs switching or belongs to an outage is not done on the way.
        var waiting = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Id != own && o.Status == OrderStatus.Open && o.CrewId == null && !o.NeedsIsolation && o.OutageId == null && o.PlannedFrom == null && o.Priority <= OrderPriority.Normal)
            .Select(o => new { o.Id, o.Title, o.Element, o.Kind, o.PlannedTo }).ToListAsync();
        List<NearbyJob> found = [];
        foreach (var o in waiting)
            if (Away(o.Element) is { } metres and <= WithinMetres) found.Add(new(o.Id, null, o.Title, o.Element, metres, LengthOf(o.Kind), o.PlannedTo is { } due ? DateOnly.FromDateTime(due) : null));
        var book = await assets.ReadSharedAsync(engine);
        var soon = book.Today.AddDays(SoonDays);
        foreach (var j in book.Jobs.Where(j => j.Order is null && !j.Plan.NeedsIsolation && j.DueOn <= soon))
            if (Away(j.Asset.Element) is { } metres and <= WithinMetres) found.Add(new(0, (j.Asset.Id, j.Plan.Id), $"{j.Plan.Title}: {j.Asset.Code}", j.Asset.Element, metres, LengthOf(j.Plan.OrderKind), j.DueOn));
        if (found.Count == 0) return [];
        var start = $"near:{own}:";
        var refused = (await db.Proposals.AsNoTracking().Where(p => p.Scope == scope && p.Kind == "near" && p.Key.StartsWith(start) && p.Decision == ProposalDecision.Rejected).Select(p => p.Key).ToListAsync()).ToHashSet();
        return [.. found.Where(f => !refused.Contains(start + f.Key)).OrderBy(f => Math.Round(f.Metres / 200)).ThenBy(f => f.Due ?? DateOnly.MaxValue).ThenBy(f => f.Order == 0).Take(Shown)];
    }

    /// <summary>Gives it to the crew of the order, or says that it is not for this drive. Both are kept as an example.</summary>
    public async Task<CommandResult> AnswerAsync(int id, string key, bool take)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return OutageDesk.Denied;
        if (engine != host.Current) return OutageDesk.Replaced;
        if (await orders.FindAsync(id) is not { } order || (await OfAsync(order)).FirstOrDefault(j => j.Key == key) is not { } job) return new(false, L("Ovaj predlog više ne važi ili je o njemu već odlučeno."));
        var (given, result) = (job.Order, new CommandResult(true, L("Neće se više nuditi uz ovaj nalog.")));
        if (take)
        {
            if (job.Job is { } due)
            {
                if (await equipment.OpenOrdersAsync([due], null) is { Ok: false } failed) return failed;
                await using var fresh = await factory.CreateDbContextAsync();
                var (asset, plan, scope) = (due.Asset, due.Plan, engine.Scope);
                given = await fresh.Orders.AsNoTracking().Where(o => o.Scope == scope && o.AssetId == asset && o.PlanId == plan && o.Status == OrderStatus.Open).MaxAsync(o => (int?)o.Id) ?? 0;
            }
            result = given == 0 ? new(false, L("Nalog nije otvoren.")) : await orders.AssignAsync(given, order.CrewId!.Value);
            if (!result.Ok) return result;
            result = new(true, L($"Nalog {given} je dodat istoj ekipi."));
        }
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "near", $"near:{id}:{key}", L($"Nalog {id}"), job.Title, new { metres = Math.Round(job.Metres), minutes = (int)job.Length.TotalMinutes, periodic = job.Job is not null }, take, take ? given : null));
        await db.SaveChangesAsync();
        return result;
    }
}
