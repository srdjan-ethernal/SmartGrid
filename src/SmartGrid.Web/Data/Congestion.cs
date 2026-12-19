using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Quarters of the next day in which the sun is expected to give more than the network of a substation takes.</summary>
/// <param name="MaxVoltage">The highest voltage of a station, per unit.</param>
public sealed record CongestionAhead(int Substation, string Name, DateTime From, DateTime To, double MaxVoltage, double MaxLoading, int Quarters);

/// <summary>What congestion management has cost in a period: energy the plants did not give, and what the chargers and batteries took away.</summary>
public sealed record CongestionCost(double CurtailedKwh, int Curtailments, double FlexKwh, int FlexRequests);

/// <param name="Evening">Expected overloads of the load and the chargers and batteries behind them.</param>
public sealed record CongestionView(CongestionMode Mode, bool Live, IReadOnlyList<CongestionArea> Areas, IReadOnlyList<CongestionAhead> Ahead,
    IReadOnlyList<FlexProposal> Evening, CongestionCost Month, DateTime MonthFrom, int Plants, int Resources);

/// <summary>
/// One page for the whole of active congestion management: at noon the sun, in the evening the load. The engine limits plants, see
/// <see cref="GridEngine.Congestion"/>; for the load this service sends requests to chargers and batteries in automatic mode.
/// </summary>
public static class Congestion
{
    /// <summary>A request goes out this long before the expected overload, so that the owner has time.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromHours(1);

    public static async Task<CongestionCost> CostAsync(DmsDb db, string scope, DateTime from, DateTime to)
    {
        var curtailed = await db.Curtailments.AsNoTracking().Where(c => c.Scope == scope && c.PlanId == GridEngine.CongestionPlan && c.StartedAt < to && (c.EndedAt == null || c.EndedAt >= from))
            .Select(c => c.EnergyKwh).ToListAsync();
        var requests = await db.FlexRequests.AsNoTracking().Where(r => r.Scope == scope && r.Status != FlexRequestStatus.Cancelled && r.From < to && r.To > from).ToListAsync();
        var flex = requests.Sum(r => r.ReliefKw * Math.Max(0, ((r.To < to ? r.To : to) - (r.From > from ? r.From : from)).TotalHours));
        return new(curtailed.Sum(), curtailed.Count, flex, requests.Count);
    }

    /// <summary>Quarters above a limit, in runs, with the worst of each run.</summary>
    public static IEnumerable<CongestionAhead> Runs(int substation, string name, IReadOnlyList<ProductionPoint> points)
    {
        CongestionAhead? run = null;
        foreach (var p in points)
        {
            var over = p.MaxVoltage > PlantStudy.MaxVoltagePu || p.Loading > PlantStudy.MaxLoadingPercent && p.SubstationKw < 0;
            if (over)
                run = run is null ? new(substation, name, p.Time, p.Time.AddMinutes(15), p.MaxVoltage, p.Loading, 1)
                    : run with { To = p.Time.AddMinutes(15), MaxVoltage = Math.Max(run.MaxVoltage, p.MaxVoltage), MaxLoading = Math.Max(run.MaxLoading, p.Loading), Quarters = run.Quarters + 1 };
            else if (run is not null) { yield return run; run = null; }
        }
        if (run is not null) yield return run;
    }

    /// <summary>
    /// In automatic mode: proposals for an overload expected within <see cref="Lead"/> that nothing was asked for yet.
    /// </summary>
    public static async Task<int> RequestAsync(GridEngine engine, IDbContextFactory<DmsDb> factory, Action<string> audit)
    {
        if (engine.Congestion != CongestionMode.Auto) return 0;
        var snapshot = engine.Snapshot;
        var now = snapshot.Time;
        var soon = snapshot.Expected.Where(o => o.At <= now + Lead).ToList();
        if (soon.Count == 0) return 0;
        await using var db = await factory.CreateDbContextAsync();
        var resources = await db.FlexibleResources.AsNoTracking().Where(r => r.Scope == engine.Scope).ToListAsync();
        if (resources.Count == 0) return 0;
        var active = await db.FlexRequests.AsNoTracking().Where(r => r.Scope == engine.Scope && r.Status == FlexRequestStatus.Active && r.To > now).ToListAsync();
        var busy = active.Select(r => r.ResourceId).ToHashSet();
        var asked = active.Select(r => r.Reason).ToHashSet();
        var count = 0;
        foreach (var proposal in Flexibility.Propose(engine.Model, snapshot.Topology, soon, [.. resources.Where(r => !busy.Contains(r.Id))]))
        {
            if (proposal.Steps.Count == 0 || asked.Contains(OutageDesk.Clip(proposal.Overload.Text, Flexibility.MaxText))) continue;
            await Flexibility.RecordAsync(db, engine.Scope, proposal, GridEngine.CongestionUser, now);
            audit(L($"Zahtev upravljivim uređajima ({proposal.Steps.Count}, {proposal.ReliefKw:N0} kW) od {proposal.From:HH:mm} do {proposal.To:HH:mm}: {proposal.Overload.Text}"));
            count += proposal.Steps.Count;
        }
        return count;
    }
}

/// <summary>Sends requests to chargers and batteries when the engine manages congestion by itself.</summary>
public sealed class CongestionWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<CongestionWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await Congestion.RequestAsync(host.Current, factory, text => host.Audit(GridEngine.CongestionUser, text));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Congestion management could not send requests");
            }
        }
    }
}

/// <summary>For pages.</summary>
public sealed class CongestionDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<CongestionView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var areas = await Task.Run(engine.StudyCongestion);
        var ahead = new List<CongestionAhead>();
        foreach (var a in areas) ahead.AddRange(Congestion.Runs(a.Substation, a.Name, await Task.Run(() => engine.ForecastPlants(a.Substation))));
        var snapshot = engine.Snapshot;
        var now = snapshot.Time;
        var month = new DateTime(now.Year, now.Month, 1);
        await using var db = await factory.CreateDbContextAsync();
        var resources = await db.FlexibleResources.AsNoTracking().Where(r => r.Scope == engine.Scope).ToListAsync();
        var busy = await db.FlexRequests.AsNoTracking().Where(r => r.Scope == engine.Scope && r.Status == FlexRequestStatus.Active && r.To > now).Select(r => r.ResourceId).ToListAsync();
        var evening = Flexibility.Propose(engine.Model, snapshot.Topology, snapshot.Expected, [.. resources.Where(r => !busy.Contains(r.Id))]);
        return new(engine.Congestion, engine.IsLive, areas, [.. ahead.OrderBy(a => a.From)], evening, await Congestion.CostAsync(db, engine.Scope, month, now), month,
            engine.Model.Plants.Count, resources.Count);
    }

    public async Task<CommandResult> SetModeAsync(CongestionMode mode)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? L("Režim menja dispečer na dužnosti."));
        var result = engine.SetCongestion(mode, user.UserName!);
        if (result.Ok) host.Audit(user.UserName!, L($"Upravljanje zagušenjem: {GridEngine.Text(mode)}"));
        return result;
    }
}
