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
        if (_islandRuns.ContainsKey(source.Name)) return new(false, L("Ostrvo ove baterije već radi."));
        var run = new IslandRun(source.Name, source.Bus, buses, source.Kw, usableKwh, 0, since ?? _now, null);
        _islandRuns[source.Name] = run with { NetKw = NetKw(run, SolarNow()) };
        if (since is null) Log(user, L($"Ostrvo baterije {source.Name} radi: {string.Join(", ", buses.Select(b => Model.Buses[b].Id))}"), Severity.Info);
        SettleIslands(L($"ostrvo {source.Name}"));
        return new(true, "");
    });

    public CommandResult EndIslandRun(string battery, string user) => Command(() =>
    {
        if (!_islandRuns.Remove(battery, out var run)) return new(false, L("Ostrvo ne radi."));
        Log(user, L($"Ostrvo baterije {battery} je završeno{(run.Stopped is null ? L($", ostalo je oko {run.LeftKwh:N0} kWh iznad rezerve") : "")}"), Severity.Info);
        SettleIslands(L($"kraj ostrva {battery}"));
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
            if (net > run.Kw) stopped = L($"potrošnja ostrva ({net:N0} kW) je veća od snage baterije ({run.Kw:N0} kW)");
            var left = Math.Max(0, run.LeftKwh - net * hours);
            if (stopped is null && left <= 0) stopped = L("baterija je stigla do rezerve");
            _islandRuns[run.Battery] = run with { LeftKwh = left, NetKw = net, Stopped = stopped };
            if (stopped is not null) Log("Ostrvo", L($"Ostrvo baterije {run.Battery} je stalo: {stopped}. Deo je bez napona; isključi ga i upiši kraj ostrva."), Severity.Critical);
        }
        SettleIslands(L("ostrvo je stalo"));
    }

    private void IslandAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var run in _islandRuns.Values)
        {
            if (run.Stopped is { } why) current[$"island:{run.Battery}"] = (Severity.Critical, L($"Ostrvo baterije {run.Battery} je stalo: {why}."));
            else if (run.HoursLeft is { } h && h < IslandWarning.TotalHours)
                current[$"island:{run.Battery}"] = (Severity.Warning, L($"Ostrvo baterije {run.Battery}: baterija traje još oko {h * 60:0} min."));
        }
    }
}

// Islands in the plans after a fault, and their way back to the network.
public sealed partial class GridEngine
{
    private IReadOnlyList<IslandSource> _islandSources = [];

    /// <summary>The batteries that may supply an island, with those whose island runs already left out. Restoration plans count on them.</summary>
    public void SetIslandSources(IReadOnlyList<IslandSource> sources)
    {
        lock (_gate) _islandSources = [.. sources.Where(s => s.Bus >= 0 && s.Bus < Model.Buses.Count)];
    }

    private IReadOnlyList<IslandSource> FreeIslandSources() => [.. _islandSources.Where(s => !_islandRuns.ContainsKey(s.Name))];

    /// <summary>
    /// When the plan leaves stations of its part without supply, the island of a battery that can carry some of them, in the
    /// state after the plan. The dispatcher starts it on site; the plan only lists the steps.
    /// </summary>
    private SwitchingPlan WithIsland(PlanInput x, SwitchingPlan plan)
    {
        if (x.Islands.Count == 0 || plan.CustomersOutAfter == 0 || x.Demand.Length == 0) return plan;
        var closed = (bool[])x.Closed.Clone();
        foreach (var s in plan.Steps) closed[s.Switch] = s.Close;
        var after = Topology.Trace(Model, closed, x.Sources);
        var core = x.Core.ToHashSet();
        var demand = x.Demand.Length < Model.NodeCount ? [.. x.Demand, .. new double[Model.NodeCount - x.Demand.Length]] : x.Demand;
        var best = IslandStudy.Study(Model, closed, after, demand, x.Solar, x.Islands, x.FaultNodes, x.Bans)
            .Where(c => c.Fits && c.Customers > 0 && c.Buses.Any(core.Contains)).MaxBy(c => c.Customers);
        if (best is null) return plan;
        return plan with
        {
            Island = new(best.Source.Name, best.Customers, best.Left, best.Hours, [.. best.Start.Select(s => s.Text)], [.. best.Return.Select(s => s.Text)], best.Source.Synchronizes),
        };
    }

    /// <summary>An island whose edge has supply from the network again can go back to it.</summary>
    private void IslandReturnAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var run in _islandRuns.Values.Where(r => r.Stopped is null))
        {
            var buses = run.Buses.ToHashSet();
            var edge = Model.Switches.FirstOrDefault(s => s.IsOperable && !_closed[s.Index] && (
                buses.Contains(s.Bus) && _topology.IsLive(Model.BranchNode(s.Branch))
                || _topology.IsLive(s.Bus) && Model.Branches[s.Branch] is var br && buses.Contains(br.From == s.Bus ? br.To : br.From)));
            if (edge is null) continue;
            var synchronizes = _islandSources.FirstOrDefault(s => s.Name == run.Battery)?.Synchronizes == true;
            current[$"island-back:{run.Battery}"] = (Severity.Warning, L($"Napajanje iz mreže je stiglo do granice ostrva {run.Battery} ({edge.Id}): vrati deo na mrežu{(synchronizes ? L(" uz sinhronizam, bez prekida.") : L("; baterija ne može da se sinhronizuje, pa deo kratko ostaje bez napona."))} Koraci su na strani Ostrvski rad."));
        }
    }
}
