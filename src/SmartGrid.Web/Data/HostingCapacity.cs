using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>How much more a station can take, each within all the limits of the network as it normally stands.</summary>
/// <param name="PvKw">A solar plant, on a sunny day with little demand. Null when the calculation has no answer.</param>
/// <param name="LoadKw">Consumption or chargers, at the winter peak.</param>
/// <param name="PvReason">What stops more solar: voltage, change of voltage or loading.</param>
public sealed record StationCapacity(Bus Station, double? PvKw, string PvReason, double? LoadKw, string LoadReason);

/// <param name="Fingerprint">The network it was made for. Another network makes it old.</param>
/// <param name="At">Time in the grid when it was made.</param>
public sealed record CapacityResult(string Scope, string Fingerprint, DateTime At, IReadOnlyList<StationCapacity> Stations)
{
    public StationCapacity? Of(int bus) => Stations.FirstOrDefault(s => s.Station.Index == bus);
}

public enum CapacityKind { Solar, Load }

/// <summary>
/// Free capacity of every station. It takes a calculation of the network for each size tried at each station, so it is
/// made in the background on request and kept until the network changes.
/// </summary>
public sealed class HostingCapacity(GridHost host, ILogger<HostingCapacity> logger)
{
    /// <summary>Steps of the map: none, a house or two, a small business, a plant.</summary>
    public static readonly double[] Steps = [50, 250, 1000];
    private readonly Lock _lock = new();
    private readonly Dictionary<string, CapacityResult> _results = [];
    private (string Scope, int Done, int Total)? _running;

    public static int Step(double? kw) => kw is not { } v ? 0 : Steps.Count(s => v >= s);

    public static string StepText(int step) => step switch
    {
        0 => L($"manje od {Steps[0]:N0} kW"),
        3 => L($"više od {Steps[^1]:N0} kW"),
        _ => L($"{Steps[step - 1]:N0}–{Steps[step]:N0} kW"),
    };

    public static double? Of(StationCapacity s, CapacityKind kind) => kind == CapacityKind.Solar ? s.PvKw : s.LoadKw;

    /// <summary>The latest result of this scope, with whether the network has changed since.</summary>
    public (CapacityResult? Result, bool Old) Latest(GridEngine engine)
    {
        lock (_lock)
        {
            if (!_results.TryGetValue(engine.Scope, out var result)) return (null, false);
            return (result, result.Fingerprint != EngineState.Fingerprint(engine.Model));
        }
    }

    public (int Done, int Total)? Progress(string scope)
    {
        lock (_lock) return _running is { } r && r.Scope == scope ? (r.Done, r.Total) : null;
    }

    public CommandResult Start(GridEngine engine, string user)
    {
        var stations = engine.Model.Buses.Where(b => !b.IsSource).ToList();
        lock (_lock)
        {
            if (_running is not null) return new(false, L("Proračun je već u toku."));
            _running = (engine.Scope, 0, stations.Count);
        }
        host.Audit(user, L($"Pokrenut proračun slobodnog kapaciteta za {stations.Count} stanica"));
        _ = Task.Run(() =>
        {
            try
            {
                var result = Calculate(engine, stations, done => { lock (_lock) _running = (engine.Scope, done, stations.Count); });
                lock (_lock) _results[engine.Scope] = result;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Free capacity could not be calculated");
            }
            finally
            {
                lock (_lock) _running = null;
            }
        });
        return new(true, L($"Proračun je pokrenut za {stations.Count} stanica. Strana se sama osvežava."));
    }

    public static CapacityResult Calculate(GridEngine engine, IReadOnlyList<Bus> stations, Action<int>? progress = null)
    {
        var fingerprint = EngineState.Fingerprint(engine.Model);
        var list = new List<StationCapacity>(stations.Count);
        foreach (var bus in stations)
        {
            var pv = engine.CheckConnection(bus.Index, Steps[0], VoltageStudy.High, 2);
            var load = engine.CheckLoad(bus.Index, 10);
            list.Add(new(bus, pv?.Largest, pv is null ? L("proračun nema rešenje") : pv.Reason, load?.Largest, load is null ? L("proračun nema rešenje") : load.Reason));
            progress?.Invoke(list.Count);
        }
        return new(engine.Scope, fingerprint, engine.Snapshot.Time, list);
    }
}

/// <summary>For pages: who may start it.</summary>
public sealed class CapacityDesk(AccessGuard guard, GridEngine engine, HostingCapacity capacity)
{
    public async Task<(CapacityResult? Result, bool Old, (int Done, int Total)? Progress)> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return (null, false, null);
        var (result, old) = capacity.Latest(engine);
        return (result, old, capacity.Progress(engine.Scope));
    }

    public async Task<CommandResult> StartAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Proračun pokreće dispečer ili administrator."));
        return capacity.Start(engine, user.UserName!);
    }
}
