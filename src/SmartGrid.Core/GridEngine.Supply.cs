namespace SmartGrid.Core;

/// <summary>
/// The 110 and 35 kV network above the substations. It decides which substations have supply and at what
/// voltage, and its loads are what the substations draw. Its switches are operated by the dispatcher; with
/// equipment they are not connected yet, so there it only estimates the flows in the normal state.
/// </summary>
public sealed partial class GridEngine
{
    /// <summary>Change of a supply voltage after which the substation is solved again at once.</summary>
    private const double SupplyChangePu = 0.0005;

    private readonly bool[] _supplyClosed = [];
    private readonly int[] _supplyTaps = [];
    private readonly SupplySolver? _supplySolver;
    private SupplyFlowResult? _supplyFlow;
    /// <summary>Per substation, null when every substation has supply.</summary>
    private bool[]? _available;
    /// <summary>Substations that have supply, null when all have. This is what the tracing starts from.</summary>
    private int[]? _sources;
    private double[]? _supplyPu;

    private Topology Trace(bool[] closed) => Topology.Trace(Model, closed, _sources);

    /// <summary>Works out which substations have supply. With equipment the busbar voltages say that, so all count as supplied.</summary>
    private void UpdateAvailability()
    {
        if (Model.Supply is not { } net || IsLive) { (_available, _sources) = (null, null); return; }
        var available = SupplyTopology.Trace(net, _supplyClosed).Available(Model);
        if (available.All(a => a)) (_available, _sources) = (null, null);
        else (_available, _sources) = (available, [.. Enumerable.Range(0, available.Length).Where(s => available[s])]);
    }

    /// <summary>Solves the supply network for what the substations draw now. Returns true when a supply voltage has moved enough to matter.</summary>
    private bool SolveSupply()
    {
        if (_supplySolver is null) return false;
        var (kw, kvar) = SupplyFlow.Demand(Model, _flow);
        _supplyFlow = _supplySolver.Solve(_supplyClosed, _supplyTaps, kw, kvar);
        _supplyFlow.Taps.CopyTo(_supplyTaps, 0);
        if (!_supplyFlow.Converged) return false;
        var previous = _supplyPu;
        _supplyPu = [.. _supplyFlow.SupplyPu.Select(v => v > 0 ? v : 1)];
        var moved = false;
        for (var s = 0; s < _supplyPu.Length; s++)
        {
            if (Math.Abs(_supplyPu[s] - (previous?[s] ?? 1)) < SupplyChangePu) continue;
            _unsolved?.Add(s);
            moved = true;
        }
        return moved;
    }

    public SwitchPreview PreviewSupply(int sw, bool close)
    {
        lock (_gate)
        {
            if (SupplyObstacle(sw, close) is { } reason) return new SwitchPreview(false, reason, 0, 0);
            var after = SupplyAfter(sw, close);
            var sources = Enumerable.Range(0, after.Length).Where(s => after[s]).ToList();
            var topology = Topology.Trace(Model, _closed, sources);
            var lost = Model.Buses.Where(b => _topology.IsLive(b.Index) && !topology.IsLive(b.Index)).Sum(b => b.Customers);
            var gained = Model.Buses.Where(b => !_topology.IsLive(b.Index) && topology.IsLive(b.Index)).Sum(b => b.Customers);
            return new SwitchPreview(true, null, lost, gained);
        }
    }

    /// <summary>Operates a switch of the supply network. In the simulation it moves at once, whether remote or not.</summary>
    public CommandResult OperateSupply(int sw, bool close, string user) => Command(() =>
    {
        var s = Model.Supply!.Switches[sw];
        if (SupplyObstacle(sw, close) is { } reason)
        {
            Log(user, $"Odbijena komanda za {s.Id}: {reason}", Severity.Warning);
            return new CommandResult(false, reason);
        }
        var before = _topology;
        _supplyClosed[sw] = close;
        UpdateAvailability();
        _topology = Trace(_closed);
        _unsolved = null;
        Log(user, $"{s.Id} {(close ? "uključen" : "isključen")}{(s.Remote ? " daljinski" : "")}", Severity.Info);
        Interruptions(-1, before, s.Id);
        return new CommandResult(true, $"{s.Id} je {(close ? "uključen" : "isključen")}");
    });

    private bool[] SupplyAfter(int sw, bool close)
    {
        var after = (bool[])_supplyClosed.Clone();
        after[sw] = close;
        return SupplyTopology.Trace(Model.Supply!, after).Available(Model);
    }

    private string? SupplyObstacle(int sw, bool close)
    {
        if (Model.Supply is not { } net) return "Mreža nema napojnu mrežu 110 i 35 kV";
        var s = net.Switches[sw];
        if (IsLive) return "Aparati mreže 110 i 35 kV još nisu povezani sa opremom";
        if (!s.IsOperable) return $"Na mestu {s.Id} nema rasklopnog aparata";
        if (_supplyClosed[sw] == close) return $"{s.Id} je već {(close ? "uključen" : "isključen")}";
        if (_plans.Any(p => p.Status == PlanStatus.Executing)) return "Plan manipulacija se izvršava";
        // A substation that gets supply back while a coupler feeds its busbar from another one would run in parallel with it.
        var after = SupplyAfter(sw, close);
        foreach (var x in Model.Substations)
        {
            if (!after[x.Index] || _available?[x.Index] != false || !_topology.IsLive(x.Bus)) continue;
            var other = Model.Substations[_topology.NodeSubstation[x.Bus]].Name;
            return $"Uključenje {s.Id} bi paralelno povezalo {x.Name} i {other} preko spojnog polja. Prvo ga isključi.";
        }
        return null;
    }

    private void SupplyAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (Model.Supply is not { } net || _supplyFlow is not { } flow) return;
        if (!flow.Converged)
        {
            current["supply"] = (Severity.Critical, "Proračun mreže 110 i 35 kV nema rešenje. Napon napojnih TS je procenjen kao nazivni.");
            return;
        }
        foreach (var e in net.Elements)
        {
            var what = e.Kind switch
            {
                SupplyKind.Transformer => $"transformatora {e.Id}",
                SupplyKind.Coupler => $"spojnog polja {e.Id}",
                SupplyKind.Line => $"voda {e.Id}",
                _ => null,
            };
            if (what is not null && flow.LoadingPercent[e.Index] >= 77) LimitAlarm(current, $"supply:{e.Id}", flow.LoadingPercent[e.Index], 80, 100, 3, $"Opterećenje {what}");
        }
        foreach (var b in net.Buses.Where(b => !double.IsNaN(flow.VoltagePu[b.Index])))
            if (Math.Abs(flow.VoltagePu[b.Index] - 1) * 100 is >= 9.7 and var deviation)
                LimitAlarm(current, $"supplyvolt:{b.Id}", deviation, 10, 15, 0.3, $"{(flow.VoltagePu[b.Index] < 1 ? "Nizak" : "Visok")} napon {b.Kv:0} kV {b.Id}: odstupanje");
        foreach (var s in Model.Substations.Where(s => _available?[s.Index] == false))
            current[$"nosupply:{s.Index}"] = (Severity.Warning, _topology.IsLive(s.Bus)
                ? $"{s.Name} nema napajanje iz mreže 110 i 35 kV. Sabirnica se napaja preko spojnog polja."
                : $"{s.Name} nema napajanje iz mreže 110 i 35 kV");
    }
}
