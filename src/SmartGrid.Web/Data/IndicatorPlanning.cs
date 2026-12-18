using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="FaultsPerYear">Trips of the feeder per year, from the outages of the last three years.</param>
public sealed record FeederIndicatorPlan(FeederSearch Search, double FaultsPerYear)
{
    /// <summary>Hours of patrol saved per year with all the proposed indicators.</summary>
    public double HoursSaved => (Search.NowKm - Search.AfterKm) / IndicatorPlanning.PatrolKmPerHour * FaultsPerYear;
}

public sealed record IndicatorPlanView(IReadOnlyList<FeederIndicatorPlan> Feeders, int Existing, int Remote);

/// <summary>Where new fault indicators in the stations shorten the search for faults the most.</summary>
public sealed class IndicatorPlanning(AccessGuard guard, GridHost host, IDbContextFactory<DmsDb> factory)
{
    /// <summary>How fast a crew goes along a cable route, looking for the fault: an assumption.</summary>
    public const double PatrolKmPerHour = 3;
    public const int Years = 3;

    public async Task<IndicatorPlanView?> ProposeAsync(int perFeeder = IndicatorPlacement.PerFeeder)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var current = host.Current;
        var model = current.Model;
        await using var db = await factory.CreateDbContextAsync();
        var have = await ExistingAsync(db, model, current.Scope);
        var since = DateTime.Now.AddYears(-Years);
        var trips = await db.Outages.AsNoTracking()
            .Where(o => o.Scope == current.Scope && o.Origin == OutageOrigin.Trip && o.StartedAt >= since)
            .GroupBy(o => o.Feeder).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var perYear = trips.ToDictionary(t => t.Key, t => t.Count / (double)Years);
        var plans = IndicatorPlacement.Propose(model, have, perFeeder)
            .Select(f => new FeederIndicatorPlan(f, perYear.GetValueOrDefault(f.Feeder)))
            .OrderByDescending(p => p.HoursSaved).ThenByDescending(p => p.Search.NowKm - p.Search.AfterKm).ToList();
        return new(plans, have.Count, model.Switches.Where(s => s.Remote).Select(s => s.Bus).Distinct().Count());
    }

    /// <summary>Stations with an indicator: a sensor over MQTT, or a signal in the SCADA list.</summary>
    public static async Task<HashSet<int>> ExistingAsync(DmsDb db, GridModel model, string scope)
    {
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<int>();
        foreach (var station in await db.Sensors.AsNoTracking().Where(s => s.Scope == scope && s.Kind == SensorKind.FaultIndicator).Select(s => s.Station).ToListAsync())
            if (buses.TryGetValue(station, out var b)) result.Add(b);
        if (GridStore.ReadSignals(await db.Scada.AsNoTracking().FirstOrDefaultAsync()) is { } config)
        {
            var switches = model.Switches.ToDictionary(s => s.Id, s => s.Bus, StringComparer.OrdinalIgnoreCase);
            foreach (var s in config.Signals.Where(s => s.Kind == SignalKind.Indicator))
                if (switches.TryGetValue(s.Element, out var bus) || buses.TryGetValue(s.Element, out bus)) result.Add(bus);
        }
        return result;
    }
}
