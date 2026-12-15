using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Regions;

/// <summary>
/// The only traffic between a region and the centre. The region always starts it: it reports its state and new journal
/// entries, and gets back the users it needs. Nothing in the reply can move a switch.
/// </summary>
public static class Exchange
{
    public const string Path = "/api/razmena";
    public const string CodeHeader = "X-Oblast";
    public const string KeyHeader = "X-Kljuc";
    public const int Batch = 500;
}

/// <param name="Instance">See <see cref="Data.SettingRow.Instance"/>.</param>
/// <param name="UsersVersion">Of the users the region has, null when it does not know.</param>
public sealed record RegionReport(Guid Instance, RegionStatus Status, IReadOnlyList<ExchangeEvent> Events, string? UsersVersion);

public sealed record ExchangeEvent(long Id, DateTime Time, DateTime RecordedAt, string Source, string Text, Severity Severity, OperatingMode Mode);

/// <param name="LastEventId">Everything up to this entry is safely stored in the centre.</param>
/// <param name="Users">Null when the region already has them.</param>
public sealed record ExchangeReply(long LastEventId, string UsersVersion, IReadOnlyList<CentralUser>? Users);

/// <param name="Role">In this region.</param>
/// <param name="Active">False until the user has chosen a password in the centre.</param>
public sealed record CentralUser(string Id, string UserName, string DisplayName, string? PasswordHash, string SecurityStamp, string Role, bool Active);

/// <summary>What the centre shows about a region.</summary>
public sealed record RegionStatus
{
    /// <summary>In the network, which may be simulated.</summary>
    public DateTime Time { get; init; }
    public OperatingMode Mode { get; init; }
    public bool ControlEnabled { get; init; }
    public string Network { get; init; } = "";
    public int Stations { get; init; }
    public int Customers { get; init; }
    public int CustomersOut { get; init; }
    public int Faults { get; init; }
    public int PlansRunning { get; init; }
    public int PlansWaiting { get; init; }
    public int CriticalAlarms { get; init; }
    public int Unacknowledged { get; init; }
    public double SupplyKw { get; init; }
    public double MaxLoading { get; init; }
    public bool DutyRequired { get; init; }
    public IReadOnlyList<string> OnDuty { get; init; } = [];
    public bool SavingFails { get; init; }
    /// <summary>Users of the centre that could not be taken over, because a local account has the same name.</summary>
    public IReadOnlyList<string> NameConflicts { get; init; } = [];
    /// <summary>How far the equipment is brought under control. Null in the simulation and from older servers.</summary>
    public RolloutSummary? Rollout { get; init; }

    public static RegionStatus Of(GridWorld world, DutyState duty, bool savingFails, IReadOnlyList<string> conflicts)
    {
        var (s, model) = (world.Engine.Snapshot, world.Engine.Model);
        return new()
        {
            Time = s.Time, Mode = world.Mode, ControlEnabled = s.Live?.ControlEnabled ?? true, Network = model.Name,
            Stations = model.Buses.Count(b => !b.IsSource), Customers = model.TotalCustomers, CustomersOut = s.CustomersOut, Faults = s.Faults.Count,
            PlansRunning = s.Plans.Count(p => p.Status == PlanStatus.Executing), PlansWaiting = s.Plans.Count(p => p.Status == PlanStatus.Proposed),
            CriticalAlarms = s.Alarms.Count(a => a is { Severity: Severity.Critical, Active: true }), Unacknowledged = s.Alarms.Count(a => !a.Acknowledged),
            SupplyKw = s.Flow.SubstationKw.Sum(), MaxLoading = model.Branches.Count == 0 ? 0 : model.Branches.Max(b => s.LoadingPercent(model, b.Index)),
            DutyRequired = duty.Required, OnDuty = [.. duty.OnDuty.Select(d => d.DisplayName)], SavingFails = savingFails, NameConflicts = conflicts,
        };
    }
}
