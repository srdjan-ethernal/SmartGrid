using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>Two planned works that cut off the same customers and could share one outage.</summary>
/// <param name="Moved">The one that goes to the time of the other, or becomes a part of it.</param>
/// <param name="Apart">Customers cut off by both, counted twice when they lose supply twice.</param>
/// <param name="Together">Customers cut off when both are done at once.</param>
/// <param name="Join">The place of one is inside the place of the other. Two orders cannot hold the same switches, so they become one order.</param>
/// <param name="Until">When the work ends after that.</param>
public sealed record WorkMerge(PlannedOutage Moved, PlannedOutage Target, int Apart, int Together, bool SameCrew, bool Join, DateTime Until);

public sealed partial class WorkOrders
{
    private const int MergeDays = 45, MergeChecks = 8;

    /// <summary>
    /// Works of the next weeks that would be better done together. Each is calculated at the time of the other, and proposed only when fewer
    /// customers lose supply. A work that waits for approval or is approved is never moved, nor an urgent one to a later day.
    /// </summary>
    public async Task<IReadOnlyList<WorkMerge>> MergesAsync()
    {
        var (now, model) = (engine.Snapshot.Time, engine.Model);
        var earliest = now.AddHours(await NoticeHoursAsync());
        var works = (await PlannedAsync(now, now.AddDays(MergeDays)))
            .Where(w => w.Order is { IsActive: true, Status: not OrderStatus.Working, PlannedFrom: { } f, PlannedTo: not null } && f > now && w.Plan is null or { Status: WorkPlanStatus.Draft or WorkPlanStatus.Submitted or WorkPlanStatus.Approved })
            .Select(w => (Work: w, Element: GridElement.Find(model, w.Order.Element))).Where(w => w.Element is not null)
            .Select(w => (w.Work, Affected: w.Element!.Affected(model).ToDictionary(b => b.Id, b => b.Customers), Nodes: w.Element.Nodes(model))).ToList();
        static bool Free(PlannedOutage w) => w.Plan is null or { Status: WorkPlanStatus.Draft };
        bool Fits(PlannedOutage moved, PlannedOutage target) => Free(moved) && target.Order.PlannedFrom >= earliest && (moved.Order.Priority < OrderPriority.High || target.Order.PlannedFrom < moved.Order.PlannedFrom);

        List<(PlannedOutage Moved, PlannedOutage Target, int Shared, bool Join)> pairs = [];
        for (var i = 0; i < works.Count; i++)
            for (var j = i + 1; j < works.Count; j++)
            {
                var (a, b) = (works[i], works[j]);
                if (a.Work.Order.PlannedFrom < b.Work.Order.PlannedTo && b.Work.Order.PlannedFrom < a.Work.Order.PlannedTo) continue;
                var shared = a.Affected.Where(x => b.Affected.ContainsKey(x.Key)).Sum(x => x.Value);
                if (shared == 0) continue;
                // One that is already agreed stays where it is; otherwise the later date, because it leaves more time to tell the customers.
                var (later, sooner) = a.Work.Order.PlannedFrom >= b.Work.Order.PlannedFrom ? (a.Work, b.Work) : (b.Work, a.Work);
                var (target, moved) = Free(later) && !Free(sooner) ? (sooner, later) : (later, sooner);
                bool Inside(PlannedOutage part, PlannedOutage whole) => (part == a.Work ? a.Nodes : b.Nodes).IsSubsetOf(whole == a.Work ? a.Nodes : b.Nodes);
                var join = a.Nodes.Overlaps(b.Nodes);
                bool Can(PlannedOutage part, PlannedOutage whole) => Fits(part, whole) && (!join || Inside(part, whole) && CanJoin(part.Order, whole.Order) && Free(whole));
                if (!Can(moved, target)) (target, moved) = (moved, target);
                if (Can(moved, target)) pairs.Add((moved, target, shared, join));
            }

        List<WorkMerge> found = [];
        await using var db = await factory.CreateDbContextAsync();
        foreach (var (moved, target, _, join) in pairs.OrderByDescending(p => p.Shared).DistinctBy(p => p.Moved.Order.Id).Take(MergeChecks))
        {
            async Task<WorkProgram?> At(PlannedOutage w, DateTime from, DateTime to, WorkProgram? beside)
            {
                var others = await OthersAsync(db, w.Order.Scope, w.Order.Id, from, to);
                if (beside is not null && others.All(o => o.Program.Element != beside.Element)) others.Add((beside.From, beside.To, beside));
                return await Task.Run(() => Calculate(w.Order.Element, from, to, others, quick: true).Program);
            }
            var (from, to, own) = (target.Order.PlannedFrom!.Value, target.Order.PlannedTo!.Value, moved.Order);
            var fixedProgram = target.Program is { } known && !target.IsStale ? known : await At(target, from, to, null);
            var alone = moved.Program is { } calculated && !moved.IsStale ? calculated : await At(moved, own.PlannedFrom!.Value, own.PlannedTo!.Value, null);
            var until = (join ? to : from) + (own.PlannedTo!.Value - own.PlannedFrom!.Value);
            if (fixedProgram is null || alone is null || (join ? await At(target, from, until, null) : await At(moved, from, until, fixedProgram)) is not { } after) continue;
            var apart = fixedProgram.CustomersDark + alone.CustomersDark;
            var together = join ? after.CustomersDark : fixedProgram.Dark.Concat(after.Dark).DistinctBy(s => s.Id).Sum(s => s.Customers);
            if (together < apart) found.Add(new(moved, target, apart, together, !join && own.CrewId is { } crew && crew == target.Order.CrewId, join, until > to ? until : to));
        }
        return found;
    }

    /// <summary>What an order is tied to must not get lost with it.</summary>
    private static bool CanJoin(OrderRow part, OrderRow whole) => part.OutageId is null && (part.AssetId is null || whole.AssetId is null);

    /// <summary>Carries out what was proposed: another time, or one order instead of two.</summary>
    public Task<CommandResult> MergeAsync(WorkMerge m) => m.Join ? JoinAsync(m.Target.Order.Id, m.Moved.Order.Id, m.Until) : MoveAsync(m.Moved.Order.Id, m.Target.Order.PlannedFrom!.Value);

    /// <summary>
    /// The work of one order becomes a step of another at the same place, with its own steps and its equipment. The first one is closed and
    /// says where its work went. The step has to be confirmed before the joined work can end.
    /// </summary>
    private async Task<CommandResult> JoinAsync(int whole, int part, DateTime until)
    {
        var joined = await ChangeAsync(whole, async (db, order, user) =>
        {
            var scope = order.Scope;
            if (await db.Orders.Include(o => o.Steps).Include(o => o.Materials).FirstOrDefaultAsync(o => o.Id == part && o.Scope == scope) is not { } other) return Gone;
            if (order.Status is not (OrderStatus.Open or OrderStatus.Assigned) || other.Status is not (OrderStatus.Open or OrderStatus.Assigned)) return new(false, L("Nalog je u međuvremenu krenuo ili je zatvoren."));
            if (!CanJoin(other, order) || other.Materials.Count > 0) return new(false, L("Ovi nalozi ne mogu da se spoje, jer su vezani za različitu opremu, prekid ili utrošen materijal."));
            if (Banned(whole).Count + Banned(part).Count > 0) return new(false, L("Prvo ukini zabrane na aparatima."));
            if ((await LockedAsync(db, whole) ?? await LockedAsync(db, part)) is { } locked) return new(false, locked);
            if (order.PlannedFrom is not { } from || from <= engine.Snapshot.Time || until <= from) return new(false, L("Taj termin je već prošao."));
            order.Steps.Add(new() { Text = OutageDesk.Clip(L($"Posao iz naloga {part}: {other.Title}"), 300) });
            foreach (var step in other.Steps.Where(s => !IsolationSteps.Contains(s.Text))) order.Steps.Add(new() { Text = step.Text });
            if (other.Description != "") order.Description = OutageDesk.Clip($"{order.Description}\n{L($"Iz naloga {part}: {other.Description}")}".Trim(), 2000);
            if (order.AssetId is null) (order.AssetId, order.PlanId) = (other.AssetId, other.PlanId);
            if (other.Priority > order.Priority) order.Priority = other.Priority;
            order.PlannedTo = until;
            await db.Calls.Where(c => c.OrderId == part && c.Scope == scope).ExecuteUpdateAsync(u => u.SetProperty(c => c.OrderId, whole));
            await ClosePlanAsync(db, other, engine.Snapshot.Time);
            (other.Status, other.Result, other.FinishedAt, other.PermissionAskedAt) = (OrderStatus.Cancelled, L($"Posao je prešao u nalog {whole}."), engine.Snapshot.Time, null);
            other.Version++;
            Complete(other, user, L($"Spojen sa nalogom {whole}"), "");
            return Complete(order, user, L($"Spojen sa nalogom {part}"), L($"Nalog {part} je sada deo naloga {whole}"));
        });
        if (!joined.Ok) return joined;
        return await CalculateAsync(whole) is { Ok: false } failed ? new(true, $"{joined.Message}. {failed.Message}") : joined;
    }
}
