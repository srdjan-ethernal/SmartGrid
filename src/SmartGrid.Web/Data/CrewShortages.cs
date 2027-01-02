using Microsoft.EntityFrameworkCore;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>When urgent work finds every crew away.</summary>
public static class CrewShortages
{
    public const int Days = 365;
    /// <summary>A longer order is done on several days, or nobody has closed it. The crew was not on it day and night.</summary>
    private static readonly TimeSpan LongestShift = TimeSpan.FromHours(12);

    public static async Task<CrewShortage?> FindAsync(DmsDb db, string scope, DateTime now)
    {
        var since = now.AddDays(-Days);
        var rows = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Cancelled && (o.CreatedAt >= since || o.FinishedAt >= since))
            .Select(o => new { o.Id, o.CrewId, o.Priority, o.OutageId, o.CreatedAt, o.StartedAt, o.FinishedAt, Left = o.Log.Where(l => l.Text == WorkOrders.LogDeparted).Min(l => (DateTime?)l.Time) }).ToListAsync();
        List<CrewAway> jobs = [];
        foreach (var o in rows)
        {
            if (o.CrewId is not { } crew || (o.Left ?? o.StartedAt) is not { } from || (o.FinishedAt ?? now) is var end && end <= from) continue;
            jobs.Add(new(o.Id, crew, from, end - from > LongestShift ? from + LongestShift : end));
        }
        var urgent = rows.Where(o => o.CreatedAt >= since && o.CreatedAt <= now && (o.OutageId is not null || o.Priority == OrderPriority.Urgent)).Select(o => new UrgentJob(o.Id, o.CreatedAt, o.StartedAt)).ToList();
        return CrewShortage.Of(urgent, jobs);
    }

    public static string Name(ShortTime t) => FaultHours.Name(new FaultTime(t.Weekend, t.Hour, null, t.Caught, 0));
}
