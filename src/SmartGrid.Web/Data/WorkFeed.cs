using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>Tells open pages that outages, calls or orders have changed.</summary>
public sealed class WorkFeed
{
    private long _version;

    public event Action? Changed;

    /// <summary>Grows with every change, before anybody is told about it.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Notify()
    {
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    /// <summary>Held while a decision about an order is made, so that bans cannot be lifted while somebody begins to work.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

public static class PlannedWork
{
    /// <summary>People rarely switch off at the very minute that was announced.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromHours(2);
    /// <summary>The return to the normal state belongs to the work too, if it does not wait too long.</summary>
    private static readonly TimeSpan ReturnMargin = TimeSpan.FromHours(12);

    /// <summary>The planned order for which this outage was made, if any.</summary>
    public static async Task<int?> FindAsync(DmsDb db, EngineState state, Outage outage, CancellationToken cancel)
    {
        var (scope, earliest, latest) = (state.Scope, outage.StartedAt - Margin, outage.StartedAt + Margin);
        // The program of a planned outage moves load with switches that are not around the place of work.
        var returned = outage.StartedAt - ReturnMargin;
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.StartedAt <= outage.StartedAt
                && (p.Status == WorkPlanStatus.Active || p.Status == WorkPlanStatus.Completed && p.FinishedAt >= returned))
            .OrderByDescending(p => p.Id).Select(p => new { p.OrderId, p.Switches }).ToListAsync(cancel);
        if (plans.FirstOrDefault(p => p.Switches.Contains(outage.Device)) is { } plan) return plan.OrderId;
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.Scope == scope && o.NeedsIsolation && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled
                && o.PlannedFrom <= latest && (o.PlannedTo == null || o.PlannedTo >= earliest))
            .OrderBy(o => o.PlannedFrom).Select(o => new { o.Id, o.Isolation }).ToListAsync(cancel);
        return orders.FirstOrDefault(o => o.Isolation.Contains(outage.Device))?.Id;
    }
}

/// <summary>Names shown on the screens and in the reports.</summary>
public static class Labels
{
    public static string Text(this OutageOrigin origin) => origin switch
    {
        OutageOrigin.Trip => L("Ispad zaštite"),
        OutageOrigin.Switching => L("Manipulacija"),
        _ => L("Prijava potrošača"),
    };

    public static string Text(this OutageCause cause) => cause switch
    {
        OutageCause.Equipment => L("Kvar opreme"),
        OutageCause.Weather => L("Vremenske prilike"),
        OutageCause.Vegetation => L("Rastinje"),
        OutageCause.Animals => L("Životinje"),
        OutageCause.ThirdParty => L("Treća lica"),
        OutageCause.Overload => L("Preopterećenje"),
        OutageCause.HumanError => L("Greška u radu"),
        OutageCause.Upstream => L("Prekid u mreži višeg napona"),
        OutageCause.Planned => L("Planirani radovi"),
        _ => L("Nije utvrđen"),
    };

    public static string Text(this CallKind kind) => kind switch
    {
        CallKind.NoSupply => L("Nema struje"),
        CallKind.BadVoltage => L("Loš napon"),
        CallKind.Danger => L("Opasnost"),
        _ => L("Drugo"),
    };

    public static string Text(this OrderKind kind) => kind switch
    {
        OrderKind.Repair => L("Otklanjanje kvara"),
        OrderKind.Maintenance => L("Održavanje"),
        OrderKind.Inspection => L("Pregled opreme"),
        OrderKind.Connection => L("Priključak"),
        _ => L("Ostalo"),
    };

    public static string Text(this OrderPriority priority) => priority switch
    {
        OrderPriority.Low => L("Nizak"),
        OrderPriority.High => L("Visok"),
        OrderPriority.Urgent => L("Hitno"),
        _ => L("Uobičajen"),
    };

    public static string Text(this OrderStatus status) => status switch
    {
        OrderStatus.Assigned => L("Dodeljen"),
        OrderStatus.EnRoute => L("Ekipa na putu"),
        OrderStatus.Working => L("U radu"),
        OrderStatus.Done => L("Završen"),
        OrderStatus.Cancelled => L("Otkazan"),
        _ => L("Otvoren"),
    };

    public static string Text(this AssetRecordKind kind) => kind switch
    {
        AssetRecordKind.Inspection => L("Pregled opreme"),
        AssetRecordKind.Measurement => L("Merenje"),
        AssetRecordKind.Maintenance => L("Održavanje"),
        AssetRecordKind.Repair => L("Popravka"),
        _ => L("Promena"),
    };

    public static string Day(DateOnly? day) => day is { } d ? d.ToString(DayFormat) : "–";

    public static string Time(DateTime? time) => time is { } t ? t.ToString(DayTimeFormat) : "–";

    public static string Text(this TimeSpan duration) =>
        duration < TimeSpan.FromMinutes(1) ? $"{duration.TotalSeconds:0} s"
        : duration < TimeSpan.FromHours(1) ? $"{Math.Floor(duration.TotalMinutes):0} min"
        : $"{Math.Floor(duration.TotalHours):0} h {duration.Minutes:00} min";
}
