namespace SmartGrid.Core;

/// <summary>
/// A small copy of the network around some substations, for studies that look only there, such as N-1. Every calculation then
/// works with arrays of the size of the area, not of the whole utility, which on a network of tens of thousands of stations is
/// most of the cost. Elements keep the order they have in the whole network, so that a study finds the same in both.
/// </summary>
/// <remarks>
/// All substations stay, with the same numbers, because the 110 and 35 kV network above them is the same. Those outside the area
/// keep only their busbar, with the whole of their demand on it, so that the supply network carries what it carries in the whole
/// network. Stations at the edge, at the other end of a section of the area, stay without anything behind them.
/// </remarks>
public sealed class AreaModel
{
    public required GridModel Model { get; init; }
    /// <summary>For each busbar of the area, its number in the whole network.</summary>
    public required int[] Buses { get; init; }
    public required int[] Branches { get; init; }
    public required int[] Switches { get; init; }
    public required int[] Feeders { get; init; }
    private int[] _busIn = [], _branchIn = [], _switchIn = [], _feederIn = [];
    private int[] _capacitors = [];
    private GridModel _whole = default!;

    public int WholeNode(int node) => Model.IsBranchNode(node) ? _whole.BranchNode(Branches[Model.BranchOfNode(node)]) : Buses[node];

    /// <returns>-1 when the node is not in the area.</returns>
    public int NodeOf(int node) => _whole.IsBranchNode(node)
        ? _branchIn[_whole.BranchOfNode(node)] is >= 0 and var b ? Model.BranchNode(b) : -1
        : _busIn[node];

    public int FeederOf(int feeder) => _feederIn[feeder];
    public int WholeFeeder(int feeder) => Feeders[feeder];

    public bool[] Closed(bool[] closed) => [.. Switches.Select(s => closed[s])];

    /// <param name="normal">The whole network in its normal state, for the demand of substations outside the area.</param>
    public PlanConditions Conditions(PlanConditions conditions, Topology normal)
    {
        var (kw, kvar) = (Buses.Select(b => conditions.Loads.Kw[b]).ToArray(), Buses.Select(b => conditions.Loads.Kvar[b]).ToArray());
        if (_whole.Supply is not null)
        {
            var inside = Model.Buses.Where(b => !b.IsSource).Select(b => normal.NodeSubstation[Buses[b.Index]]).Where(s => s >= 0).ToHashSet();
            var (sumKw, sumKvar) = (new double[_whole.Substations.Count], new double[_whole.Substations.Count]);
            for (var bus = 0; bus < _whole.Buses.Count; bus++)
                if (normal.NodeSubstation[bus] is >= 0 and var s && !inside.Contains(s)) (sumKw[s], sumKvar[s]) = (sumKw[s] + conditions.Loads.Kw[bus], sumKvar[s] + conditions.Loads.Kvar[bus]);
            foreach (var s in _whole.Substations.Where(s => !inside.Contains(s.Index)))
                (kw[_busIn[s.Bus]], kvar[_busIn[s.Bus]]) = (sumKw[s.Index], sumKvar[s.Index]);
        }
        var loads = new BusLoads(kw, kvar)
        {
            SupplyPu = conditions.Loads.SupplyPu,
            CapacitorsOff = conditions.Loads.CapacitorsOff is { } off ? [.. _capacitors.Select(c => off[c])] : null,
        };
        return conditions with { Loads = loads };
    }

    /// <param name="substations">The area; see <see cref="NetworkAreas"/>.</param>
    public static AreaModel Create(GridModel model, Topology normal, IReadOnlyCollection<int> substations)
    {
        var area = substations as IReadOnlySet<int> ?? substations.ToHashSet();
        bool Inside(int node) => normal.NodeSubstation[node] is >= 0 and var s && area.Contains(s);
        var branches = model.Branches.Where(b => Inside(model.BranchNode(b.Index))).Select(b => b.Index).ToArray();
        var keep = new bool[model.Buses.Count];
        foreach (var b in model.Buses) keep[b.Index] = b.IsSource || Inside(b.Index);
        foreach (var b in branches) (keep[model.Branches[b].From], keep[model.Branches[b].To]) = (true, true);
        var buses = Enumerable.Range(0, model.Buses.Count).Where(b => keep[b]).ToArray();
        var busIn = Index(buses, model.Buses.Count);
        var branchIn = Index(branches, model.Branches.Count);
        var switches = model.Switches.Where(s => busIn[s.Bus] >= 0 && branchIn[s.Branch] >= 0).Select(s => s.Index).ToArray();
        var switchIn = Index(switches, model.Switches.Count);
        var feeders = model.Feeders.Where(f => switchIn[f.HeadSwitch] >= 0).Select(f => f.Index).ToArray();
        var feederIn = Index(feeders, model.Feeders.Count);
        var capacitors = model.Capacitors.Where(c => busIn[c.Bus] >= 0).Select(c => c.Index).ToArray();

        var part = new GridModel
        {
            Name = model.Name, Diagram = model.Diagram, NominalKv = model.NominalKv, Supply = model.Supply,
            Buses = [.. buses.Select((b, i) => model.Buses[b] with { Index = i })],
            Branches = [.. branches.Select((b, i) => model.Branches[b] with
            {
                Index = i, From = busIn[model.Branches[b].From], To = busIn[model.Branches[b].To],
                SwitchFrom = switchIn[model.Branches[b].SwitchFrom], SwitchTo = switchIn[model.Branches[b].SwitchTo],
            })],
            Switches = [.. switches.Select((s, i) => model.Switches[s] with { Index = i, Bus = busIn[model.Switches[s].Bus], Branch = branchIn[model.Switches[s].Branch] })],
            Substations = [.. model.Substations.Select(s => s with { Bus = busIn[s.Bus] })],
            Feeders = [.. feeders.Select((f, i) => model.Feeders[f] with { Index = i, HeadSwitch = switchIn[model.Feeders[f].HeadSwitch] })],
            Plants = [.. model.Plants.Where(p => busIn[p.Bus] >= 0).Select((p, i) => p with { Index = i, Bus = busIn[p.Bus] })],
            Capacitors = [.. capacitors.Select((c, i) => model.Capacitors[c] with { Index = i, Bus = busIn[model.Capacitors[c].Bus] })],
            Regulators = [.. model.Regulators.Where(r => branchIn[r.Branch] >= 0).Select((r, i) => r with { Index = i, Branch = branchIn[r.Branch] })],
            Protections = [.. model.Protections.Where(p => p.Switch < switchIn.Length && switchIn[p.Switch] >= 0).Select(p => p with { Switch = switchIn[p.Switch] })],
        };
        return new()
        {
            Model = part, Buses = buses, Branches = branches, Switches = switches, Feeders = feeders,
            _busIn = busIn, _branchIn = branchIn, _switchIn = switchIn, _feederIn = feederIn, _capacitors = capacitors, _whole = model,
        };
    }

    private static int[] Index(int[] kept, int count)
    {
        var index = new int[count];
        Array.Fill(index, -1);
        for (var i = 0; i < kept.Length; i++) index[kept[i]] = i;
        return index;
    }
}
