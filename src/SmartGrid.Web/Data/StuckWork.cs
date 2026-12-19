using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>How long work may take beyond what was expected before the dispatcher is warned. Zero turns a check off.</summary>
public sealed record StuckLimits(int OverEstimate = 15, int WithoutCrew = 15, int PermissionWait = 10, int PlannedOverrun = 15, int KeyCustomers = 15)
{
    public static StuckLimits Read(IConfiguration configuration)
    {
        int Minutes(string name, int usual) => int.TryParse(configuration[$"Escalation:{name}Minutes"], out var m) ? Math.Max(0, m) : usual;
        var usual = new StuckLimits();
        return new(Minutes(nameof(OverEstimate), usual.OverEstimate), Minutes(nameof(WithoutCrew), usual.WithoutCrew),
            Minutes(nameof(PermissionWait), usual.PermissionWait), Minutes(nameof(PlannedOverrun), usual.PlannedOverrun), Minutes(nameof(KeyCustomers), usual.KeyCustomers));
    }
}

/// <summary>An outage whose important customers have not all been told yet.</summary>
public sealed record UntoldOutage(int Outage, int Untold, DateTime Since);

/// <summary>
/// Outages, orders and planned works that take longer than they should. The texts do not count minutes, so that an
/// alarm stays the same alarm while its cause lasts.
/// </summary>
public static class StuckWork
{
    public static bool IsPlanned(OutageRow o) => o.Cause == OutageCause.Planned || o.PlannedOrderId is not null;

    public static Dictionary<string, (Severity Severity, string Text)> Find(DateTime now, StuckLimits limits,
        IEnumerable<OutageRow> running, IReadOnlyDictionary<int, RestorationEstimate?> estimates, IEnumerable<OrderRow> active,
        IEnumerable<(OrderRow Order, WorkPlanStatus Status)> planned, IEnumerable<UntoldOutage> untold)
    {
        var found = new Dictionary<string, (Severity, string)>();
        bool Past(DateTime? from, int minutes) => minutes > 0 && from is { } at && now - at >= TimeSpan.FromMinutes(minutes);

        foreach (var o in running.Where(o => o.EndedAt is null && !StuckWork.IsPlanned(o)))
        {
            var (expected, whose) = o.EstimatedAt is { } at ? (at, L("dispečera")) : estimates.GetValueOrDefault(o.Id) is { } e ? (e.Expected, L("sistema")) : (default(DateTime?), "");
            if (Past(expected, limits.OverEstimate))
                found[$"outage:{o.Id}"] = (Severity.Warning, L($"Prekid {o.Id} traje duže od procene {whose} ({expected:HH:mm}). Proveri procenu i javi kontakt centru."));
        }
        foreach (var o in active.Where(o => o.IsActive))
        {
            if (o is { Status: OrderStatus.Open, CrewId: null } && (o.OutageId is not null || o.Priority >= OrderPriority.High) && Past(o.CreatedAt, limits.WithoutCrew))
                found[$"crew:{o.Id}"] = (o.Priority == OrderPriority.Urgent ? Severity.Critical : Severity.Warning,
                    L($"Nalog {o.Id} ({o.Title}) je bez ekipe od {o.CreatedAt:HH:mm}."));
            if (o is { Status: OrderStatus.Assigned or OrderStatus.EnRoute } && Past(o.PermissionAskedAt, limits.PermissionWait))
                found[$"permission:{o.Id}"] = (Severity.Warning,
                    L($"{(o.Crew is { } c ? c.Name : L("Ekipa"))} od {o.PermissionAskedAt:HH:mm} čeka dozvolu za rad na nalogu {o.Id}."));
        }
        foreach (var (o, status) in planned.Where(p => p.Status == WorkPlanStatus.Active && p.Order.IsActive))
            if (Past(o.PlannedTo, limits.PlannedOverrun))
                found[$"overrun:{o.Id}"] = (Severity.Warning, L($"Planirani rad {o.Id} ({o.Title}) je najavljen do {o.PlannedTo:HH:mm} i još traje."));
        foreach (var u in untold.Where(u => u.Untold > 0 && Past(u.Since, limits.KeyCustomers)))
            found[$"notify:{u.Outage}"] = (Severity.Warning, L($"Prekid {u.Outage}: važni potrošači bez napona nisu obavešteni ({u.Untold})."));
        return found;
    }
}

/// <summary>Looks at outages, orders and planned works every few seconds and tells the engine which of them are stuck.</summary>
public sealed class StuckWatch(GridHost host, IDbContextFactory<DmsDb> factory, StuckLimits limits, ILogger<StuckWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await CheckAsync(host.Current, stoppingToken); }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning("Stuck work could not be checked: {Reason}", ex.Message);
            }
        }
    }

    public async Task CheckAsync(GridEngine engine, CancellationToken cancel = default)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var reports = new OutageReports(factory);
        var running = await reports.RunningAsync(scope);
        var estimates = running.Any(o => o.EstimatedAt is null && !StuckWork.IsPlanned(o)) ? await reports.EstimatesAsync(scope, now) : new Dictionary<int, RestorationEstimate?>();
        await using var db = await factory.CreateDbContextAsync(cancel);
        var active = await db.Orders.AsNoTracking().Include(o => o.Crew)
            .Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).ToListAsync(cancel);
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.Status == WorkPlanStatus.Active)
            .Select(p => new { p.OrderId, p.Status }).ToListAsync(cancel);
        var byId = active.ToDictionary(o => o.Id);
        var planned = plans.Where(p => byId.ContainsKey(p.OrderId)).Select(p => (byId[p.OrderId], p.Status));
        var untold = await KeyContacts.UntoldAsync(db, running, cancel);
        engine.SetStuckAlarms(StuckWork.Find(now, limits, running, estimates, active, planned, untold));
    }
}
