namespace SmartGrid.Core;

public sealed partial class GridEngine
{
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
        lock (_gate)
        {
            (closed, topology, demand) = ((bool[])_closed.Clone(), _topology, (double[])_demand.Clone());
            var sun = Demand.SolarFactor(_now) * (1 - 0.8 * _cloud);
            solar = new double[Model.NodeCount];
            foreach (var b in Model.Buses) solar[b.Index] = b.PvKwp * sun;
            foreach (var p in Model.Plants) solar[p.Bus] += p.PossibleKw(sun) * Allowed(p.Index) / 100;
            faulty = [.. _faults.SelectMany(f => f.Nodes)];
            // Until a fault is located, the whole feeder it tripped may hold it.
            _normal ??= Topology.Trace(Model, Model.NormalState());
            foreach (var f in _faults.Where(f => !f.Located))
                if (Model.FeederOfHead(f.TrippedBreaker) is >= 0 and var feeder)
                    faulty.UnionWith(Enumerable.Range(0, Model.NodeCount).Where(n => _normal.NodeFeeder[n] == feeder));
        }
        if (demand.Length < Model.NodeCount) Array.Resize(ref demand, Model.NodeCount);
        return IslandStudy.Study(Model, closed, topology, demand, solar, sources, faulty);
    }
}
