using Microsoft.EntityFrameworkCore;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Hours">At work in the last 24 hours.</param>
/// <param name="Order">On which order the crew is now, null when on none.</param>
public sealed record CrewLoad(CrewRow Crew, double Hours, int? Order, string Title);

/// <summary>Crews that have been at work for too long. Tired people make mistakes, and here a mistake costs a life.</summary>
public static class CrewRest
{
    /// <returns>Those near the limit or over it, the most tired first.</returns>
    public static async Task<IReadOnlyList<CrewLoad>> FindAsync(DmsDb db, string scope, DateTime now)
    {
        var since = now.AddHours(-24);
        var rows = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.CrewId != null && (o.Status == OrderStatus.EnRoute || o.Status == OrderStatus.Working || o.Status == OrderStatus.Done && o.FinishedAt >= since))
            .Select(o => new { o.Id, o.Title, Crew = o.CrewId!.Value, o.Status, o.StartedAt, o.FinishedAt, Left = o.Log.Where(l => l.Text == WorkOrders.LogDeparted).Max(l => (DateTime?)l.Time) }).ToListAsync();
        if (rows.Count == 0) return [];
        var crews = await db.Crews.AsNoTracking().Where(c => c.Active).ToListAsync();
        List<CrewLoad> found = [];
        foreach (var crew in crews)
        {
            var own = rows.Where(o => o.Crew == crew.Id && (o.Left ?? o.StartedAt) is not null).ToList();
            var hours = CrewHours.Of(own.Select(o => ((o.Left ?? o.StartedAt)!.Value, o.FinishedAt)), now);
            if (hours < CrewHours.Near) continue;
            var current = own.Where(o => o.Status != OrderStatus.Done).MaxBy(o => o.Id);
            found.Add(new(crew, hours, current?.Id, current?.Title ?? ""));
        }
        return [.. found.OrderByDescending(c => c.Hours)];
    }
}
