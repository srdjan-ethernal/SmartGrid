namespace SmartGrid.Core;

/// <param name="Violation">How far past the limits, zero when within them. Comparable between different switchings.</param>
/// <param name="WholeSubstation">Moving load to another feeder of the same substation does not help.</param>
internal sealed record SupplyCheck(double Violation, double Loading, double Voltage, int Substation, int Feeder, bool WholeSubstation)
{
    public bool Ok => Violation == 0;
}

/// <summary>
/// Says whether a node can be supplied with the switches in given positions. Remembers what it has been asked, because
/// different ways of searching come to the same positions over and over.
/// </summary>
internal sealed class SupplyChecker
{
    /// <summary>Voltage that no busbar is above, for an estimate of the current that cannot be too high.</summary>
    private const double HighestPu = 1.1;

    private readonly NetworkPart _part;
    private readonly GridModel _model;
    private readonly PlanLimits _limits;
    private readonly BusLoads _loads;
    private readonly bool[] _start;
    private readonly int[] _taps;
    private readonly Dictionary<string, SupplyCheck> _known = [];
    private readonly double[] _nodeKw, _nodeKvar;
    private readonly int[][] _switchesAt;
    /// <summary>Per node: substation whose busbar it is, or -1.</summary>
    private readonly int[] _sourceAt;
    private readonly List<int> _order = [];
    private readonly int[] _seen, _parent;
    private int _walk;

    private int _asked;

    /// <summary>Calculations done so far. Finding an answer that is already known costs a small part of one.</summary>
    public int Effort => _known.Count + _asked / 20;

    public SupplyChecker(NetworkPart part, PlanLimits limits, bool[] start)
    {
        (_part, _model, _limits, _start) = (part, part.Model, limits, start);
        _loads = new BusLoads([.. part.Buses.Select(b => limits.Loads.Kw[b])], [.. part.Buses.Select(b => limits.Loads.Kvar[b])])
        {
            SupplyPu = limits.Loads.SupplyPu is { } supply ? [.. part.Substations.Select(s => supply[s])] : null,
        };
        (_nodeKw, _nodeKvar) = (new double[_model.NodeCount], new double[_model.NodeCount]);
        _switchesAt = [.. Enumerable.Range(0, _model.NodeCount).Select(n => _model.SwitchesAt(n).ToArray())];
        (_seen, _parent, _sourceAt) = (new int[_model.NodeCount], new int[_model.NodeCount], new int[_model.NodeCount]);
        Array.Fill(_sourceAt, -1);
        foreach (var s in _model.Substations) _sourceAt[s.Bus] = s.Index;
        // The regulators will have followed the demand by the time the plan is needed, so every check begins there.
        _taps = limits.Settle(_model, Topology.Trace(_model, start), _loads, part.Substations);
    }

    public bool HasLoad(int bus) => _loads.Kw[bus] > 0;

    /// <summary>
    /// Limits along the feeder and the transformer that supply the node, and in the network above. Trouble elsewhere in
    /// a large network must not stop a restoration that has nothing to do with it.
    /// </summary>
    public SupplyCheck At(bool[] state, int node)
    {
        _asked++;
        var key = Key(state, node);
        if (!_known.TryGetValue(key, out var check)) _known[key] = check = Calculate(state, node);
        return check;
    }

    /// <summary>The node and every switch that is not where it was at the start.</summary>
    public string Key(bool[] state, int node)
    {
        Span<char> text = stackalloc char[64];
        var length = 0;
        text[length++] = (char)(node >> 16);
        text[length++] = (char)node;
        ReadOnlySpan<bool> a = state, b = _start;
        for (var i = 0; ; i++)
        {
            i += a[i..].CommonPrefixLength(b[i..]);
            if (i >= a.Length) break;
            if (length + 2 > text.Length) { Span<char> more = new char[text.Length * 2]; text.CopyTo(more); text = more; }
            text[length++] = (char)(i >> 16);
            text[length++] = (char)i;
        }
        return new string(text[..length]);
    }

    private SupplyCheck Calculate(bool[] state, int node)
    {
        var substation = SourceOf(state, node);
        if (substation < 0) return new(double.PositiveInfinity, double.PositiveInfinity, 0, -1, -1, true);
        if (Estimate(state, substation, node) is { } hopeless) return hopeless;
        var topology = Topology.Trace(_model, state, [substation]);
        if (!topology.IsRadial) return new(double.PositiveInfinity, double.PositiveInfinity, 0, -1, -1, true);
        var feeder = topology.NodeFeeder[node];
        var check = Judge(topology, substation, feeder, _loads, out var flow);
        if (!check.Ok || _limits.IsSupplyIdeal) return check;

        var (kw, kvar) = PlanLimits.Demand(_model, Topology.Trace(_model, state), _loads);
        (kw[substation], kvar[substation]) = PlanLimits.DemandOf(flow, _model.Substations[substation]);
        var (overload, supply) = _limits.Supply(_part.Substations.Select((s, i) => (s, kw[i], kvar[i])));
        if (overload > 0) return check with { Violation = double.IsFinite(overload) ? (overload - SwitchingPlanner.MaxLoadingPercent) / 100 : 10, WholeSubstation = true };
        return PlanLimits.Differs(supply, _limits.Loads.SupplyPu, _part.Substations[substation])
            ? Judge(topology, substation, feeder, _loads with { SupplyPu = [.. _part.Substations.Select(s => supply![s])] }, out _) : check;
    }

    /// <summary>The only substation joined to the node, -1 when there is none or more than one.</summary>
    private int SourceOf(bool[] state, int node)
    {
        var found = -1;
        Walk(state, node);
        foreach (var n in _order)
        {
            if (_sourceAt[n] < 0) continue;
            if (found >= 0) return -1;
            found = _sourceAt[n];
        }
        return found;
    }

    /// <summary>Everything joined to the node, nearer nodes first. Nothing is allocated, since this is done thousands of times.</summary>
    private void Walk(bool[] state, int node)
    {
        _walk++;
        _order.Clear();
        _order.Add(node);
        (_seen[node], _parent[node]) = (_walk, -1);
        for (var i = 0; i < _order.Count; i++)
            foreach (var sw in _switchesAt[_order[i]])
            {
                if (!state[sw] || _model.OtherNode(sw, _order[i]) is var next && _seen[next] == _walk) continue;
                (_seen[next], _parent[next]) = (_walk, sw);
                _order.Add(next);
            }
    }

    /// <summary>Adds up the demand behind every cable. What is too much even without losses needs no further calculation.</summary>
    private SupplyCheck? Estimate(bool[] state, int substation, int node)
    {
        var source = _model.Substations[substation];
        Walk(state, source.Bus);
        var feeder = -1;
        for (var n = node; feeder < 0 && _parent[n] is >= 0 and var sw; n = _model.OtherNode(sw, n)) feeder = _model.FeederOfHead(sw);

        double transformer = 0, line = 0;
        var amps = 1 / (Math.Sqrt(3) * _model.Kv(source.Bus) * HighestPu);
        for (var i = _order.Count - 1; i >= 0; i--)
        {
            var n = _order[i];
            var isCable = _model.IsBranchNode(n);
            if (!isCable) { _nodeKw[n] += _loads.Kw[n]; _nodeKvar[n] += _loads.Kvar[n]; }
            var (kw, kvar) = (_nodeKw[n], _nodeKvar[n]);
            (_nodeKw[n], _nodeKvar[n]) = (0, 0);
            var kva = Math.Sqrt(kw * kw + kvar * kvar);
            if (_parent[n] is not (>= 0 and var sw)) { transformer = kva / (source.RatedMva * 1000) * 100 * 100 / _limits.Allowed(_part.Substations[substation]); continue; }
            var parent = _model.OtherNode(sw, n);
            _nodeKw[parent] += kw;
            _nodeKvar[parent] += kvar;
            if (isCable && kva * amps / _model.Branches[_model.BranchOfNode(n)].Cable.AmpacityA * 100 is var loading && loading > line && loading > SwitchingPlanner.MaxLoadingPercent && OnFeeder(n, feeder)) line = loading;
        }
        var worst = Math.Max(transformer, line);
        return worst <= SwitchingPlanner.MaxLoadingPercent ? null
            : new((worst - SwitchingPlanner.MaxLoadingPercent) / 100, worst, 0, substation, feeder, transformer > SwitchingPlanner.MaxLoadingPercent);
    }

    private bool OnFeeder(int node, int feeder)
    {
        for (var n = node; _parent[n] is >= 0 and var sw; n = _model.OtherNode(sw, n))
            if (_model.FeederOfHead(sw) is >= 0 and var head) return head == feeder;
        return false;
    }

    private SupplyCheck Judge(Topology topology, int substation, int feeder, BusLoads loads, out PowerFlowResult flow)
    {
        flow = _limits.Solve(_model, topology, loads, substation, _part.Substations, _taps);
        if (!flow.Converged) return new(10, double.PositiveInfinity, 0, substation, feeder, true);
        var allowed = _limits.Allowed(_part.Substations[substation]);
        var (loading, voltage, _) = PlanLimits.Worst(_model, topology, flow, f => f == feeder, substation, allowed);
        var transformer = Math.Max(0, flow.SubstationLoadingPercent[substation] * 100 / allowed - SwitchingPlanner.MaxLoadingPercent) / 100;
        var line = Math.Max(0, loading - SwitchingPlanner.MaxLoadingPercent) / 100;
        var low = Math.Max(0, SwitchingPlanner.MinVoltagePu - voltage) * 5;
        var unprotected = _limits.Unprotected(_model, topology, flow, substation, f => f == feeder, _part);
        return new(Math.Max(line, transformer) + low + unprotected, loading, voltage, substation, feeder, transformer > 0);
    }
}
