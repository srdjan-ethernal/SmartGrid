using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="Pending">Requests for connection that are counted: received and not yet decided, when they were asked for.</param>
public sealed record GrowthRun(string Scope, string Fingerprint, GrowthResult Result, bool Pending, string MadeBy);

/// <summary>The latest plan of development by scope, for the plan of investments.</summary>
public sealed class GrowthPlans
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, GrowthRun> _results = [];

    public GrowthRun? Latest(GridEngine engine)
    {
        lock (_lock) return _results.GetValueOrDefault(engine.Scope);
    }

    /// <summary>The latest one, only if it was made for the network as it is now.</summary>
    public GrowthResult? Fresh(GridEngine engine) => Latest(engine) is { } run && run.Fingerprint == EngineState.Fingerprint(engine.Model) ? run.Result : null;

    public void Keep(GrowthRun run)
    {
        lock (_lock) _results[run.Scope] = run;
    }
}

/// <summary>For pages: the plan of development with the requests for connection that the system knows of.</summary>
public sealed class GrowthDesk(AccessGuard guard, GridHost host, GridEngine engine, GrowthPlans plans, IDbContextFactory<DmsDb> factory)
{
    public async Task<GrowthRun?> ViewAsync() => await guard.RequireAsync(Roles.All) is null ? null : plans.Latest(engine);

    public bool IsOld(GrowthRun run) => run.Fingerprint != EngineState.Fingerprint(engine.Model);

    public async Task<CommandResult> RunAsync(GrowthOptions options, bool pending)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return OutageDesk.Denied;
        if (options.Years is < 1 or > GrowthStudy.MaxYears) return new(false, L($"Broj godina mora biti od 1 do {GrowthStudy.MaxYears}."));
        if (options.GrowthPercent is < -10 or > 20 || options.ChargersPer100 is < 0 or > 50 || options.ChargerKw is < 0 or > 50
            || options.SolarPer100 is < 0 or > 50 || options.SolarKwp is < 0 or > 100 || !double.IsFinite(options.GrowthPercent + options.ChargersPer100 + options.ChargerKw + options.SolarPer100 + options.SolarKwp))
            return new(false, L("Rast mora biti od −10% do 20% godišnje, punjača i solara na krovu do 50 na 100 potrošača, snaga punjača do 50 kW, a solara do 100 kWp.")); 
        var known = await KnownAsync(pending);
        var model = engine.Model;
        var result = await Task.Run(() => engine.StudyGrowth(options, known));
        plans.Keep(new(engine.Scope, EngineState.Fingerprint(model), result, pending, user.UserName!));
        host.Audit(user.UserName!, L($"Plan razvoja mreže za {options.Years} godina: {result.Future.Count()} mesta prelazi granicu"));
        return new(true, result.Limits.Count == 0 ? L("Mreža za ceo period ostaje u granicama.") : L($"Mesta koja prelaze granicu: {result.Limits.Count}."));
    }

    /// <summary>
    /// Approved requests come on next year; received and checked ones too, when asked for. Plants count at summer noon only.
    /// </summary>
    private async Task<IReadOnlyList<GrowthLoad>> KnownAsync(bool pending)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Set<ConnectionRequestRow>().AsNoTracking()
            .Where(r => r.Scope == engine.Scope && r.Status != ConnectionStatus.Rejected).ToListAsync();
        var buses = engine.Model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        return [.. rows.Where(r => (pending || r.Status == ConnectionStatus.Approved) && buses.ContainsKey(r.Station))
            .Select(r => new GrowthLoad(buses[r.Station], r.Kw, 1, $"{r.Applicant} ({r.Station})", r.Kind == ConnectionKind.Plant))];
    }
}
