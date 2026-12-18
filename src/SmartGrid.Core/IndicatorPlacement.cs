namespace SmartGrid.Core;

/// <summary>A station where a new fault indicator shortens the search for faults the most.</summary>
/// <param name="BeforeKm">Cable that a crew has to go along, on average per fault of the feeder, before it.</param>
/// <param name="AfterKm">The same with this indicator and those proposed before it on the feeder.</param>
public sealed record IndicatorSpot(string Feeder, string Station, double BeforeKm, double AfterKm, int Customers)
{
    public double SavedKm => BeforeKm - AfterKm;
}

/// <summary>A feeder: how long a fault is searched for now, and the indicators that would shorten it.</summary>
public sealed record FeederSearch(string Feeder, double LengthKm, double NowKm, IReadOnlyList<IndicatorSpot> Proposed)
{
    public double AfterKm => Proposed.Count == 0 ? NowKm : Proposed[^1].AfterKm;
}

/// <summary>
/// Where to put fault indicators. After a fault the indicators and the remote stations tell between which of them the fault
/// is; that part is what a crew has to go along. A fault is as likely on every kilometre, so the expected search is the sum,
/// over the parts, of their length squared, divided by the length of the feeder. Indicators are added one at a time where they
/// cut the most. In the normal switching state.
/// </summary>
public static class IndicatorPlacement
{
    public const int PerFeeder = 3;

    /// <param name="indicators">Stations that have an indicator already, besides the remote ones.</param>
    public static IReadOnlyList<FeederSearch> Propose(GridModel model, IReadOnlySet<int> indicators, int perFeeder = PerFeeder)
    {
        var topology = Topology.Trace(model, model.NormalState());
        var bounds = new HashSet<int>(indicators);
        foreach (var s in model.Switches.Where(s => s.Remote)) bounds.Add(s.Bus);
        var result = new List<FeederSearch>();
        foreach (var feeder in model.Feeders)
        {
            var nodes = topology.Order.Where(n => topology.NodeFeeder[n] == feeder.Index).ToList();
            var length = nodes.Where(model.IsBranchNode).Sum(n => model.Branches[model.BranchOfNode(n)].LengthKm);
            if (length <= 0) continue;
            var candidates = nodes.Where(n => !model.IsBranchNode(n) && !model.Buses[n].IsSource && !bounds.Contains(n)).ToList();
            var mine = new HashSet<int>(bounds);
            var now = Search(model, topology, nodes, mine, length);
            var proposed = new List<IndicatorSpot>();
            var before = now;
            for (var i = 0; i < perFeeder && candidates.Count > 0; i++)
            {
                var (best, after) = (-1, before);
                foreach (var c in candidates)
                {
                    mine.Add(c);
                    var km = Search(model, topology, nodes, mine, length);
                    mine.Remove(c);
                    if (km < after - 1e-9) (best, after) = (c, km);
                }
                if (best < 0) break;
                mine.Add(best);
                candidates.Remove(best);
                proposed.Add(new(feeder.Id, model.Buses[best].Id, before, after, Below(model, topology, nodes, best)));
                before = after;
            }
            result.Add(new(feeder.Id, length, now, proposed));
        }
        return result;
    }

    /// <summary>The expected length to go along per fault, for nodes listed parents first.</summary>
    private static double Search(GridModel model, Topology topology, List<int> nodes, HashSet<int> bounds, double length)
    {
        var part = new Dictionary<int, int>(nodes.Count);
        var km = new Dictionary<int, double>();
        foreach (var n in nodes)
        {
            var parent = topology.ParentSwitch[n] is >= 0 and var sw ? model.OtherNode(sw, n) : -1;
            var p = bounds.Contains(n) || parent < 0 || !part.TryGetValue(parent, out var up) ? n : up;
            part[n] = p;
            if (model.IsBranchNode(n)) km[p] = km.GetValueOrDefault(p) + model.Branches[model.BranchOfNode(n)].LengthKm;
        }
        return km.Values.Sum(k => k * k) / length;
    }

    /// <summary>Customers behind the station, who wait less for supply when the fault behind it is found sooner.</summary>
    private static int Below(GridModel model, Topology topology, List<int> nodes, int station)
    {
        var behind = new HashSet<int> { station };
        var customers = 0;
        foreach (var n in nodes)
        {
            if (n == station || topology.ParentSwitch[n] is not (>= 0 and var sw) || !behind.Contains(model.OtherNode(sw, n))) continue;
            behind.Add(n);
            if (!model.IsBranchNode(n)) customers += model.Buses[n].Customers;
        }
        return customers + model.Buses[station].Customers;
    }
}
