using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record PlacementRun(string Scope, string Fingerprint, PlacementResult Result, int HistorySections);

/// <summary>
/// Where new remote control pays most. The search weighs N-1 of every feeder again for every place it tries, so it runs in the
/// background, one at a time, and is kept until the network changes.
/// </summary>
public sealed class SwitchPlacements(GridHost host, ILogger<SwitchPlacements> logger)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PlacementRun> _results = [];
    private (string Scope, int Done, int Total)? _running;
    private Task _last = Task.CompletedTask;

    public Task Last { get { lock (_lock) return _last; } }

    public (PlacementRun? Run, bool Old) Latest(GridEngine engine)
    {
        lock (_lock)
            return _results.TryGetValue(engine.Scope, out var run) ? (run, run.Fingerprint != EngineState.Fingerprint(engine.Model)) : (null, false);
    }

    public (int Done, int Total)? Progress(string scope)
    {
        lock (_lock) return _running is { } r && r.Scope == scope ? (r.Done, r.Total) : null;
    }

    public CommandResult Start(GridEngine engine, string user, PlacementOptions options, IReadOnlyDictionary<string, double> history)
    {
        lock (_lock)
        {
            if (_running is not null) return new(false, L("Proračun je već u toku."));
            _running = (engine.Scope, 0, 1);
        }
        host.Audit(user, L($"Pokrenut predlog mesta za {options.Most} daljinskih aparata"));
        var task = Task.Run(() =>
        {
            try
            {
                var fingerprint = EngineState.Fingerprint(engine.Model);
                var result = engine.StudyPlacement(options, history, (done, total) => { lock (_lock) _running = (engine.Scope, done, total); });
                lock (_lock) _results[engine.Scope] = new(engine.Scope, fingerprint, result, history.Count);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Places for remote switches could not be found");
            }
            finally
            {
                lock (_lock) _running = null;
            }
        });
        lock (_lock) _last = task;
        return new(true, L("Proračun je pokrenut. Strana se sama osvežava."));
    }
}

/// <summary>For pages: who may start it, and the history of faults it uses.</summary>
public sealed class PlacementDesk(AccessGuard guard, GridEngine engine, SwitchPlacements placements, OutageReports outages)
{
    public const int MaxPlaces = 50;

    public async Task<(PlacementRun? Run, bool Old, (int Done, int Total)? Progress)> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return (null, false, null);
        var (run, old) = placements.Latest(engine);
        return (run, old, placements.Progress(engine.Scope));
    }

    public async Task<CommandResult> StartAsync(PlacementOptions options)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Proračun pokreće dispečer ili administrator."));
        if (options.Most is < 1 or > MaxPlaces) return new(false, L($"Broj mesta mora biti od 1 do {MaxPlaces}."));
        if (options.FaultsPerKm is < 0 or > 10 || options.RemoteCost <= 0 || options.NewSwitchCost <= 0)
            return new(false, L("Učestanost kvarova mora biti od 0 do 10 po km godišnje, a cene veće od nule."));
        var t = options.Times;
        if (t.RemoteMinutes < 0 || t.CrewMinutes < t.RemoteMinutes || t.RepairMinutes < t.CrewMinutes)
            return new(false, L("Vremena moraju ići redom: daljinski, pa ekipa, pa popravka."));
        return placements.Start(engine, user.UserName!, options, await HistoryAsync());
    }

    /// <summary>Own faults a year by section in the last years, from the outages that the system has recorded.</summary>
    public async Task<IReadOnlyDictionary<string, double>> HistoryAsync()
    {
        var today = AssetReports.Today(engine);
        var (from, to) = (today.AddYears(-AssetRules.FailureYears).ToDateTime(default), today.AddDays(1).ToDateTime(default));
        var report = await outages.ComputeAsync(engine.Scope, engine.Model.TotalCustomers, from, to, engine.Snapshot.Time);
        return report.Outages.Where(AssetReports.IsOwnFailure).Where(o => o.Section is not null && engine.Model.Branches.Any(b => b.Id == o.Section))
            .GroupBy(o => o.Section!).ToDictionary(g => g.Key, g => g.Count() / (double)AssetRules.FailureYears);
    }
}
