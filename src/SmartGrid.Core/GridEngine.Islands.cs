namespace SmartGrid.Core;

/// <param name="LeftKwh">Energy above the reserve.</param>
/// <param name="NetKw">What the battery gives now: demand of the island less its solar.</param>
/// <param name="Stopped">Why the island had to stop, null while it works.</param>
public sealed record IslandRun(string Battery, int Bus, IReadOnlyList<int> Buses, double Kw, double LeftKwh, double NetKw, DateTime Since, string? Stopped)
{
    public double? HoursLeft => Stopped is not null ? 0 : NetKw > 1e-6 ? LeftKwh / NetKw : null;
}

public sealed partial class GridEngine
{
    /// <summary>An island is reported when its battery lasts less than this.</summary>
    public static readonly TimeSpan IslandWarning = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, IslandRun> _islandRuns = new(StringComparer.Ordinal);

    /// <summary>
    /// Parts without supply that these batteries could supply alone, in the present switching state. The system does not
    /// switch an island on: the dispatcher follows the steps, and the battery forms the network at its station.
    /// </summary>
    public IReadOnlyList<IslandCase> StudyIslands(IReadOnlyList<IslandSource> sources)
    {
        bool[] closed;
        Topology topology;
        double[] demand, solar;
        HashSet<int> faulty;
        string?[] tags;
        lock (_gate)
        {
            (closed, topology, demand, tags) = ((bool[])_closed.Clone(), _topology, (double[])_demand.Clone(), (string?[])_tags.Clone());
            solar = SolarNow();
            faulty = [.. _faults.SelectMany(f => f.Nodes)];
            // Until a fault is located, the whole feeder it tripped may hold it.
            _normal ??= Topology.Trace(Model, Model.NormalState());
            foreach (var f in _faults.Where(f => !f.Located))
                if (Model.FeederOfHead(f.TrippedBreaker) is >= 0 and var feeder)
                    faulty.UnionWith(Enumerable.Range(0, Model.NodeCount).Where(n => _normal.NodeFeeder[n] == feeder));
        }
        if (demand.Length < Model.NodeCount) Array.Resize(ref demand, Model.NodeCount);
        return IslandStudy.Study(Model, closed, topology, demand, solar, sources, faulty, tags);
    }

    /// <summary>What the solar plants and roofs of every bus could give now.</summary>
    private double[] SolarNow()
    {
        var sun = Demand.SolarFactor(_now) * (1 - 0.8 * _cloud);
        var solar = new double[Model.NodeCount];
        foreach (var b in Model.Buses) solar[b.Index] = b.PvKwp * sun;
        foreach (var p in Model.Plants) solar[p.Bus] += p.PossibleKw(sun) * Allowed(p.Index) / 100;
        return solar;
    }

    public IReadOnlyList<IslandRun> IslandRuns { get { lock (_gate) return [.. _islandRuns.Values]; } }

    /// <summary>Buses that have voltage from an island that works, while the network does not supply them.</summary>
    private readonly Dictionary<int, string> _islanded = [];

    /// <summary>Has voltage, from the network or from an island.</summary>
    private bool Supplied(int node) => _topology.IsLive(node) || _islanded.ContainsKey(node);

    private Dictionary<int, string> IslandedBuses() => new(_islanded);

    /// <summary>
    /// Brings the buses of the islands in line with the runs: an island that stopped no longer supplies, and a bus that the
    /// network supplies again leaves the island. The records of the interruptions follow, as after switching.
    /// </summary>
    private void SettleIslands(string? cause)
    {
        if (RefreshIslanded() && !_warmingUp) Interruptions(-1, _topology, cause);
    }

    /// <returns>True when the buses of the islands changed.</returns>
    private bool RefreshIslanded()
    {
        if (_islandRuns.Count == 0 && _islanded.Count == 0) return false;
        var now = new Dictionary<int, string>();
        foreach (var run in _islandRuns.Values.Where(r => r.Stopped is null))
            foreach (var b in run.Buses)
                if (b >= 0 && b < Model.NodeCount && !_topology.IsLive(b)) now.TryAdd(b, run.Battery);
        if (now.Count == _islanded.Count && now.All(p => _islanded.TryGetValue(p.Key, out var x) && x == p.Value)) return false;
        _islanded.Clear();
        foreach (var (b, name) in now) _islanded[b] = name;
        return true;
    }

    /// <summary>
    /// The dispatcher has started an island. From here on the energy of the battery follows the demand and the sun of the
    /// island, and its customers count as supplied: the interruption of their stations ends while the island works.
    /// </summary>
    public CommandResult StartIslandRun(IslandSource source, IReadOnlyList<int> buses, double usableKwh, string user, DateTime? since = null) => Command(() =>
    {
        if (_islandRuns.ContainsKey(source.Name)) return new(false, "Ostrvo ove baterije već radi.");
        var run = new IslandRun(source.Name, source.Bus, buses, source.Kw, usableKwh, 0, since ?? _now, null);
        _islandRuns[source.Name] = run with { NetKw = NetKw(run, SolarNow()) };
        if (since is null) Log(user, $"Ostrvo baterije {source.Name} radi: {string.Join(", ", buses.Select(b => Model.Buses[b].Id))}", Severity.Info);
        SettleIslands($"ostrvo {source.Name}");
        return new(true, "");
    });

    public CommandResult EndIslandRun(string battery, string user) => Command(() =>
    {
        if (!_islandRuns.Remove(battery, out var run)) return new(false, "Ostrvo ne radi.");
        Log(user, $"Ostrvo baterije {battery} je završeno" + (run.Stopped is null ? $", ostalo je oko {run.LeftKwh:N0} kWh iznad rezerve" : ""), Severity.Info);
        SettleIslands($"kraj ostrva {battery}");
        return new(true, "");
    });

    private double NetKw(IslandRun run, double[] solar) => run.Buses.Sum(b => Math.Max(0, _demand[b]) - solar[b]);

    /// <summary>Spends the energy of the islands over the time that passes.</summary>
    private void MoveIslands(double hours)
    {
        if (_islandRuns.Count == 0) return;
        var solar = SolarNow();
        foreach (var run in _islandRuns.Values.Where(r => r.Stopped is null).ToList())
        {
            var net = NetKw(run, solar);
            string? stopped = null;
            if (net > run.Kw) stopped = $"potrošnja ostrva ({net:N0} kW) je veća od snage baterije ({run.Kw:N0} kW)";
            var left = Math.Max(0, run.LeftKwh - net * hours);
            if (stopped is null && left <= 0) stopped = "baterija je stigla do rezerve";
            _islandRuns[run.Battery] = run with { LeftKwh = left, NetKw = net, Stopped = stopped };
            if (stopped is not null) Log("Ostrvo", $"Ostrvo baterije {run.Battery} je stalo: {stopped}. Deo je bez napona; isključi ga i upiši kraj ostrva.", Severity.Critical);
        }
        SettleIslands("ostrvo je stalo");
    }

    private void IslandAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var run in _islandRuns.Values)
        {
            if (run.Stopped is { } why) current[$"island:{run.Battery}"] = (Severity.Critical, $"Ostrvo baterije {run.Battery} je stalo: {why}.");
            else if (run.HoursLeft is { } h && h < IslandWarning.TotalHours)
                current[$"island:{run.Battery}"] = (Severity.Warning, $"Ostrvo baterije {run.Battery}: baterija traje još oko {h * 60:0} min.");
        }
    }
}
