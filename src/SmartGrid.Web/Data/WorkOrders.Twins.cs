using Microsoft.EntityFrameworkCore;
using SmartGrid.Core.Learning;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>Two open orders for the same work.</summary>
/// <param name="Keep">The one that stays: already begun, with isolation, or the older one.</param>
public sealed record OrderTwin(OrderRow Keep, OrderRow Drop, IReadOnlyList<string> Common);

public sealed partial class WorkOrders
{
    public static async Task<IReadOnlyList<OrderTwin>> TwinsAsync(DmsDb db, string scope)
    {
        var open = (await db.Orders.AsNoTracking().Include(o => o.Materials).Where(o => o.Scope == scope && o.Element != "" && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).ToListAsync()).ToDictionary(o => o.Id);
        static string Tie(OrderRow o) => o is { OutageId: null, AssetId: null, PlanId: null } ? "" : $"{o.OutageId}|{o.AssetId}|{o.PlanId}";
        return [.. TwinOrders.Find(open.Values.Select(o => new OpenWork(o.Id, o.Element, o.Kind.ToString(), o.Title, Tie(o), o.PlannedFrom))).Select(t =>
        {
            var pair = new[] { open[t.First], open[t.Second] }.OrderByDescending(o => o.Status is OrderStatus.EnRoute or OrderStatus.Working).ThenByDescending(o => o.NeedsIsolation).ThenBy(o => o.Id).ToList();
            return new OrderTwin(pair[0], pair[1], t.Common);
        }).Where(t => CanClose(t.Keep, t.Drop) is null)];
    }

    private static string? CanClose(OrderRow keep, OrderRow drop) =>
        !keep.IsActive || drop.Status is not (OrderStatus.Open or OrderStatus.Assigned) ? L("Nalog je u međuvremenu krenuo ili je zatvoren.")
        : drop.Materials.Count > 0 || drop.NeedsIsolation && !keep.NeedsIsolation || Differs(keep.OutageId, drop.OutageId) || Differs(keep.AssetId, drop.AssetId) || Differs(keep.PlanId, drop.PlanId) ? L("Ovi nalozi ne mogu da se spoje, jer su vezani za različitu opremu, prekid ili utrošen materijal.")
        : null;

    private static bool Differs(int? a, int? b) => a is not null && b is not null && a != b;

    /// <summary>Closes the second order for the same work. Its calls, its description and what it was tied to go to the first one.</summary>
    public Task<CommandResult> CloseTwinAsync(int keep, int drop) => ChangeAsync(keep, async (db, order, user) =>
    {
        var scope = order.Scope;
        if (await db.Orders.Include(o => o.Steps).Include(o => o.Materials).FirstOrDefaultAsync(o => o.Id == drop && o.Scope == scope) is not { } other || drop == keep) return Gone;
        if (CanClose(order, other) is { } reason) return new(false, reason);
        if (Banned(drop).Count > 0) return new(false, L("Prvo ukini zabrane na aparatima."));
        if (await LockedAsync(db, drop) is { } locked) return new(false, locked);
        if (other.Description != "" && !order.Description.Contains(other.Description, StringComparison.OrdinalIgnoreCase)) order.Description = OutageDesk.Clip($"{order.Description}\n{L($"Iz naloga {drop}: {other.Description}")}".Trim(), 2000);
        (order.OutageId, order.AssetId, order.PlanId) = (order.OutageId ?? other.OutageId, order.AssetId ?? other.AssetId, order.PlanId ?? other.PlanId);
        if (other.Priority > order.Priority) order.Priority = other.Priority;
        await db.Calls.Where(c => c.OrderId == drop && c.Scope == scope).ExecuteUpdateAsync(u => u.SetProperty(c => c.OrderId, keep));
        await ClosePlanAsync(db, other, engine.Snapshot.Time);
        (other.Status, other.Result, other.FinishedAt, other.PermissionAskedAt) = (OrderStatus.Cancelled, L($"Isti posao je u nalogu {keep}."), engine.Snapshot.Time, null);
        other.Version++;
        Complete(other, user, L($"Zatvoren, isti posao je u nalogu {keep}"), "");
        return Complete(order, user, L($"Preuzeo isti posao iz naloga {drop}"), L($"Nalog {drop} je zatvoren, ostaje nalog {keep}"));
    });
}
