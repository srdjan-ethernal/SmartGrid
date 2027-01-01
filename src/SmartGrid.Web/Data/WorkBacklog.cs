using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Late">Orders that are not late yet but will be, with the day when they will probably be done.</param>
public sealed record BacklogView(Backlog Figures, int Waiting, IReadOnlyList<(OrderRow Order, DateTime Ready)> Late);

/// <summary>Whether the crews can do what was promised, at the speed at which they have been working.</summary>
public static class WorkBacklog
{
    private const double LongestHours = 12;

    public static async Task<BacklogView?> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var from = now.AddDays(-7 * Backlog.WeeksBack);
        var usual = await DayPlanDesk.LengthsAsync(db, engine);
        double Usual(OrderKind kind) => (usual.TryGetValue(kind, out var known) ? known.Length : DayPlanDesk.Usual(kind)).TotalHours;
        double Hours(DateTime? a, DateTime? b, OrderKind kind) => b - a is { Ticks: > 0 } length && length.TotalHours <= LongestHours ? length.TotalHours : Usual(kind);

        var open = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).ToListAsync();
        if (open.Count == 0) return null;
        var done = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= from && o.FinishedAt <= now).Select(o => new { o.Kind, o.StartedAt, o.FinishedAt }).ToListAsync();
        var closed = await db.Orders.Where(o => o.Scope == scope && (o.Status == OrderStatus.Done || o.Status == OrderStatus.Cancelled) && o.FinishedAt >= from).Select(o => new { o.CreatedAt, o.PlannedFrom, o.FinishedAt }).ToListAsync();
        var crews = await db.Crews.CountAsync(c => c.Active);
        var figures = Backlog.Of([.. open.Select(o => new WaitingWork(o.Id, (int)o.Priority, Hours(o.PlannedFrom, o.PlannedTo, o.Kind), o.PlannedTo, o.CreatedAt))],
            [.. done.Select(o => (o.FinishedAt!.Value, Hours(o.StartedAt, o.FinishedAt, o.Kind)))], 
            [.. closed.Select(o => new OrderLife(o.CreatedAt, o.PlannedFrom, o.FinishedAt)), .. open.Select(o => new OrderLife(o.CreatedAt, o.PlannedFrom, null))], crews, now);
        if (figures is null) return null;
        var byId = open.ToDictionary(o => o.Id);
        return new(figures, open.Count, [.. figures.Late.Where(l => l.Work.Due >= now).OrderBy(l => l.Work.Due).Select(l => (byId[l.Work.Id], l.Ready))]);
    }

    public static IReadOnlyList<string> Why(BacklogView v)
    {
        List<string> why = [L($"Čeka {v.Waiting} naloga, oko {v.Figures.Hours:0} h posla. U dobroj nedelji ekipe završe oko {v.Figures.PerWeek:0} h, pa je to posao za {v.Figures.Weeks:0.0} nedelja.")];
        if (v.Figures.Growth > 0) why.Add(L($"Zaostatak raste: nedeljno se otvori {v.Figures.Growth:0.0} naloga više nego što se zatvori."));
        else if (v.Figures.Growth < 0) why.Add(L($"Zaostatak se smanjuje: nedeljno se zatvori {-v.Figures.Growth:0.0} naloga više nego što se otvori."));
        return why;
    }
}
