namespace SmartGrid.Core;

/// <summary>Result of tracing the network from the substations through closed switches.</summary>
public sealed class Topology
{
    public const int Dead = -1;
    /// <summary>Substation busbars are live but belong to no feeder.</summary>
    public const int SourceBus = -2;

    /// <summary>Feeder index per node, or <see cref="Dead"/> / <see cref="SourceBus"/>.</summary>
    public required int[] NodeFeeder { get; init; }
    /// <summary>Substation index per node, -1 when dead.</summary>
    public required int[] NodeSubstation { get; init; }
    /// <summary>Switch through which the node is supplied, -1 for roots and dead nodes.</summary>
    public required int[] ParentSwitch { get; init; }
    /// <summary>Live nodes, parents before children.</summary>
    public required IReadOnlyList<int> Order { get; init; }
    /// <summary>False when a loop or a parallel between substations exists.</summary>
    public bool IsRadial => Loops.Count == 0;
    /// <summary>Substations whose networks are in a loop or work in parallel.</summary>
    public required IReadOnlySet<int> Loops { get; init; }

    /// <summary>The same as <see cref="Trace"/> after one switch has moved, but only its surroundings are traced again.</summary>
    /// <param name="sources">Substations that have supply, null when all have.</param>
    public Topology After(GridModel model, bool[] closed, int sw, IReadOnlyList<int>? sources = null)
    {
        // In a loop it is not clear which substation a node belongs to.
        if (!IsRadial) return Trace(model, closed, sources);
        var s = model.Switches[sw];
        var around = new[] { NodeSubstation[s.Bus], NodeSubstation[model.BranchNode(s.Branch)] }.Where(x => x >= 0).Distinct().ToArray();
        var part = Trace(model, closed, around);
        if (!part.IsRadial) return Trace(model, closed, sources);
        bool Stays(int node) => NodeSubstation[node] is >= 0 and var x && !around.Contains(x);
        var order = new List<int>(Order.Count);
        foreach (var node in Order)
        {
            if (!Stays(node)) continue;
            order.Add(node);
            // Reached from both sides.
            if (part.IsLive(node)) return Trace(model, closed, sources);
            (part.NodeFeeder[node], part.NodeSubstation[node], part.ParentSwitch[node]) = (NodeFeeder[node], NodeSubstation[node], ParentSwitch[node]);
        }
        order.AddRange(part.Order);
        return new Topology { NodeFeeder = part.NodeFeeder, NodeSubstation = part.NodeSubstation, ParentSwitch = part.ParentSwitch, Order = order, Loops = part.Loops };
    }

    public bool IsLive(int node) => NodeFeeder[node] != Dead;

    /// <param name="substations">Traces only what these supply. The rest is reported as dead, so ask only about their part.</param>
    public static Topology Trace(GridModel model, bool[] closed, IEnumerable<int>? substations = null)
    {
        var n = model.NodeCount;
        var feeder = new int[n];
        var substation = new int[n];
        var parent = new int[n];
        Array.Fill(feeder, Dead);
        Array.Fill(substation, -1);
        Array.Fill(parent, -1);

        var order = new List<int>(substations is null ? n : 0);
        var queue = new Queue<int>();
        var loops = new HashSet<int>();

        foreach (var s in substations is null ? model.Substations : substations.Select(i => model.Substations[i]))
        {
            feeder[s.Bus] = SourceBus;
            substation[s.Bus] = s.Index;
            queue.Enqueue(s.Bus);
        }

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            order.Add(node);
            foreach (var sw in model.SwitchesAt(node))
            {
                if (!closed[sw] || sw == parent[node]) continue;
                var next = model.OtherNode(sw, node);
                if (feeder[next] != Dead) { loops.Add(substation[node]); loops.Add(substation[next]); continue; }
                feeder[next] = model.FeederOfHead(sw) is >= 0 and var head ? head : feeder[node];
                substation[next] = substation[node];
                parent[next] = sw;
                queue.Enqueue(next);
            }
        }

        return new Topology
        {
            NodeFeeder = feeder, NodeSubstation = substation, ParentSwitch = parent,
            Order = order, Loops = loops,
        };
    }

    /// <summary>Switches between the node and its substation, nearest to the node first.</summary>
    public IEnumerable<int> PathToSource(GridModel model, int node)
    {
        while (ParentSwitch[node] is var sw and >= 0)
        {
            yield return sw;
            node = model.OtherNode(sw, node);
        }
    }

    /// <summary>All nodes reachable from the seeds through closed switches accepted by the filter.</summary>
    public static HashSet<int> Flood(GridModel model, bool[] closed, IEnumerable<int> seeds, Func<int, bool>? passable = null)
    {
        var seen = new HashSet<int>(seeds);
        var stack = new Stack<int>(seen);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var sw in model.SwitchesAt(node))
            {
                if (!closed[sw] || (passable is not null && !passable(sw))) continue;
                var next = model.OtherNode(sw, node);
                if (seen.Add(next)) stack.Push(next);
            }
        }
        return seen;
    }

    public int CustomersOut(GridModel model) => model.Buses.Where(b => !IsLive(b.Index)).Sum(b => b.Customers);
}
