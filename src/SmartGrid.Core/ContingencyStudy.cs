using System.Text.Json.Serialization;

namespace SmartGrid.Core;

public enum ContingencyOutcome
{
    /// <summary>Everybody outside the faulty section gets supply again by remote control.</summary>
    Remote,
    /// <summary>Everybody, but only after a crew has switched by hand.</summary>
    Crew,
    /// <summary>Some customers outside the faulty section stay without supply until the repair.</summary>
    Lost,
}

/// <summary>One fault: a section between two switches out of service, at the highest demand of the period.</summary>
/// <param name="Section">Sections and stations that only a repair brings back.</param>
/// <param name="CustomersOff">Without supply right after the fault: the whole feeder, until the breaker is closed again.</param>
/// <param name="WaitRemote">Outside the faulty section, still without supply after remote switching.</param>
/// <param name="WaitCrew">Outside the faulty section, still without supply after the crews have switched too.</param>
/// <param name="Limited">A reserve exists for those who wait, but the limits do not allow it.</param>
public sealed record Contingency(int Feeder, string FeederId, int First, string Section, IReadOnlyList<string> Stations, int CustomersInSection,
    int CustomersOff, int WaitRemote, int WaitCrew, double KwRemote, double KwCrew, bool Limited, int Steps)
{
    [JsonIgnore] public ContingencyOutcome Outcome => WaitCrew > 0 ? ContingencyOutcome.Lost : WaitRemote > 0 ? ContingencyOutcome.Crew : ContingencyOutcome.Remote;
}

/// <summary>The worst fault of a feeder by what it leaves.</summary>
public sealed record FeederContingency(int Feeder, string Id, int Sections, int Lost, int Crew, int WorstCustomers, double WorstKw, string? Worst);

public sealed record ContingencyResult(DateTime From, TimeSpan Period, IReadOnlyList<Contingency> Faults)
{
    /// <summary>Outages above the feeders: transformers of the substations and the 110 and 35 kV network. See <see cref="SupplyContingencyStudy"/>.</summary>
    public IReadOnlyList<SupplyContingency> Supply { get; init; } = [];

    [JsonIgnore] public IReadOnlyList<FeederContingency> Feeders => [.. Faults.GroupBy(f => (f.Feeder, f.FeederId)).Select(g =>
    {
        var worst = g.MaxBy(f => (f.WaitCrew, f.KwCrew, f.WaitRemote));
        return new FeederContingency(g.Key.Feeder, g.Key.FeederId, g.Count(), g.Count(f => f.Outcome == ContingencyOutcome.Lost),
            g.Count(f => f.Outcome == ContingencyOutcome.Crew), worst!.WaitCrew, worst.KwCrew, worst.WaitCrew > 0 ? worst.Section : null);
    }).OrderByDescending(f => f.WorstCustomers).ThenByDescending(f => f.Crew).ThenBy(f => f.Id)];
}

/// <summary>
/// N-1 for the medium voltage network as it normally stands: a fault in every section between two switches, one at a time, and what
/// the switching that FLISR and the crews would do leaves without supply outside the faulty section. The demand is the highest one of
/// the period, which a repair may well last into.
/// </summary>
public static class ContingencyStudy
{
    /// <summary>The server has the network to watch at the same time.</summary>
    private static readonly ParallelOptions Half = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <summary>Every section between two switches on a feeder, by the first node of it in the order of supply.</summary>
    public static IReadOnlyList<(int Feeder, HashSet<int> Nodes)> Sections(GridModel model, Topology normal)
    {
        var seen = new bool[model.NodeCount];
        var sections = new List<(int, HashSet<int>)>();
        foreach (var node in normal.Order)
        {
            if (seen[node] || normal.NodeFeeder[node] is not (>= 0 and var feeder)) continue;
            var nodes = model.SolidSection(node);
            nodes.RemoveWhere(n => normal.NodeFeeder[n] != feeder);
            foreach (var n in nodes) seen[n] = true;
            if (nodes.Count > 0) sections.Add((feeder, nodes));
        }
        return sections;
    }

    /// <summary>The faults of these feeders only, one after another, for a study that runs many of them side by side.</summary>
    public static List<Contingency> Faults(GridModel model, PlanConditions conditions, DateTime from, IReadOnlySet<int> feeders)
    {
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var areas = new NetworkAreas(model, normal);
        return [.. Sections(model, normal).Where(s => feeders.Contains(s.Feeder))
            .Select(s => One(model, closed, normal, conditions, from, s.Feeder, s.Nodes, areas)).OfType<Contingency>()];
    }

    public static ContingencyResult Run(GridModel model, PlanConditions conditions, DateTime from, TimeSpan period, Action<int, int>? progress = null)
    {
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var sections = Sections(model, normal);
        var faults = new Contingency?[sections.Count];
        var areas = new NetworkAreas(model, normal);
        var done = 0;
        Parallel.For(0, sections.Count, Half, i =>
        {
            faults[i] = One(model, closed, normal, conditions, from, sections[i].Feeder, sections[i].Nodes, areas);
            progress?.Invoke(Interlocked.Increment(ref done), sections.Count);
        });
        return new(from, period, [.. faults.OfType<Contingency>().OrderByDescending(f => f.WaitCrew).ThenByDescending(f => f.WaitRemote).ThenBy(f => f.FeederId).ThenBy(f => f.First)]);
    }

    /// <summary>The breaker at the head of the feeder trips, then the same two steps as in the engine: remote control, and crews from what that has left.</summary>
    /// <param name="areas">
    /// To look only at the surroundings of the feeder. Without them every step traces the whole network, which on a network of a whole
    /// utility costs more than the rest of the work.
    /// </param>
    public static Contingency? One(GridModel model, bool[] closed, Topology normal, PlanConditions conditions, DateTime from, int feeder, HashSet<int> section,
        NetworkAreas? areas = null)
    {
        if (areas is null) return Solve(model, closed, normal, conditions, from, feeder, section);
        // The same in a copy of the surroundings: see AreaModel.
        var part = areas.Part(normal.NodeSubstation[section.First()], conditions);
        var area = part.Area;
        var local = area.Closed(closed);
        var found = Solve(area.Model, local, Topology.Trace(area.Model, local), part.Conditions, from, area.FeederOf(feeder), [.. section.Select(area.NodeOf)]);
        return found is null ? null : found with { Feeder = feeder, First = areas.First(section) };
    }

    private static Contingency? Solve(GridModel model, bool[] closed, Topology normal, PlanConditions conditions, DateTime from, int feeder, HashSet<int> section)
    {
        var tripped = (bool[])closed.Clone();
        tripped[model.Feeders[feeder].HeadSwitch] = false;
        Topology Trace() => Topology.Trace(model, tripped);
        var off = Trace();
        int[] core = [.. normal.Order.Where(n => normal.IsLive(n) && !off.IsLive(n))];
        if (core.Length == 0) return null;
        var bans = new string?[model.Switches.Count];
        var steps = 0;
        var limited = false;
        var (remote, remoteKw) = Restore(allowManual: false);
        var (crew, crewKw) = Restore(allowManual: true);

        var stations = section.Where(n => !model.IsBranchNode(n)).OrderBy(n => n).Select(n => model.Buses[n]).ToList();
        var branches = section.Where(model.IsBranchNode).Select(n => model.Branches[model.BranchOfNode(n)].Id).Distinct().Order().ToList();
        var name = branches.Count == 0 ? string.Join(", ", stations.Select(b => b.Id))
            : branches.Count <= 3 ? string.Join(", ", branches) : L($"{string.Join(", ", branches.Take(3))} i još {branches.Count - 3}");
        var first = normal.Order.First(section.Contains);
        return new(feeder, model.Feeders[feeder].Id, first, name, [.. stations.Select(b => b.Id)], stations.Sum(b => b.Customers),
            core.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers), remote, crew, remoteKw, crewKw, limited, steps);

        (int Customers, double Kw) Restore(bool allowManual)
        {
            var left = Trace();
            int[] dark = [.. core.Where(n => !left.IsLive(n))];
            if (dark.Length > 0)
            {
                var plan = SwitchingPlanner.Restore(model, PlanScope.Around(model, left, dark), tripped, bans, section,
                    new PlanLimits(model, left, conditions), allowManual, 0, from, SwitchingPlanner.QuickSearch);
                foreach (var step in plan.Steps) tripped[step.Switch] = step.Close;
                steps += plan.Steps.Count;
                limited |= plan.Limited;
                left = Trace();
            }
            var waiting = core.Where(n => !left.IsLive(n) && !section.Contains(n) && !model.IsBranchNode(n)).ToList();
            return (waiting.Sum(n => model.Buses[n].Customers), waiting.Sum(n => conditions.Loads.Kw[n]));
        }
    }
}

/// <summary>The substations around each substation and what they supply, so that a study of one place need not look at the whole network.</summary>
/// <param name="rings">
/// How far from the substation: a plan of restoration takes the neighbours of the dark part and their neighbours (see
/// <see cref="PlanScope.Around"/>), and one more ring is kept for safety.
/// </param>
public sealed class NetworkAreas(GridModel model, Topology normal, int rings = 3)
{
    private readonly int[] _position = Positions(model, normal);
    private readonly List<int>[] _nodes = Group(model, normal);
    private readonly HashSet<int>[] _near = Neighbours(model, normal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, NetworkArea> _areas = new();

    public NetworkArea Of(int substation) => _areas.GetOrAdd(substation, s =>
    {
        var found = new HashSet<int> { s };
        var edge = new List<int> { s };
        for (var ring = 0; ring < rings && edge.Count > 0; ring++)
            edge = [.. edge.SelectMany(x => _near[x]).Where(found.Add)];
        int[] substations = [.. found.Order()];
        int[] nodes = [.. substations.SelectMany(x => _nodes[x]).OrderBy(n => _position[n])];
        int[] switches = [.. nodes.SelectMany(model.SwitchesAt).Distinct().Order()];
        return new(substations, nodes, switches);
    });

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Lazy<(AreaModel Area, PlanConditions Conditions)>> _parts = new();
    private PlanConditions? _conditions;

    /// <summary>The copy of the area of a substation, made once for one set of conditions.</summary>
    public (AreaModel Area, PlanConditions Conditions) Part(int substation, PlanConditions conditions)
    {
        lock (_parts)
        {
            if (!ReferenceEquals(_conditions, conditions)) (_conditions, _) = (conditions, _parts.Count > 0 ? Clear() : 0);
        }
        return _parts.GetOrAdd(substation, s => new(() =>
        {
            var area = AreaModel.Create(model, normal, Of(s).Substations);
            return (area, area.Conditions(conditions, normal));
        })).Value;

        int Clear() { _parts.Clear(); return 0; }
    }

    /// <summary>The node of the section nearest to the substation.</summary>
    public int First(IEnumerable<int> section) => section.Where(n => _position[n] >= 0).MinBy(n => _position[n]);

    private static int[] Positions(GridModel model, Topology normal)
    {
        var position = new int[model.NodeCount];
        Array.Fill(position, -1);
        for (var i = 0; i < normal.Order.Count; i++) position[normal.Order[i]] = i;
        return position;
    }

    private static List<int>[] Group(GridModel model, Topology normal)
    {
        var nodes = Enumerable.Range(0, model.Substations.Count).Select(_ => new List<int>()).ToArray();
        foreach (var n in normal.Order) if (normal.NodeSubstation[n] is >= 0 and var s) nodes[s].Add(n);
        return nodes;
    }

    private static HashSet<int>[] Neighbours(GridModel model, Topology normal)
    {
        var near = Enumerable.Range(0, model.Substations.Count).Select(_ => new HashSet<int>()).ToArray();
        foreach (var sw in model.Switches)
        {
            var (a, b) = (normal.NodeSubstation[sw.Bus], normal.NodeSubstation[model.BranchNode(sw.Branch)]);
            if (a < 0 || b < 0 || a == b) continue;
            near[a].Add(b);
            near[b].Add(a);
        }
        return near;
    }
}

/// <param name="Nodes">Live in the normal state, in the order of supply.</param>
/// <param name="Switches">At the nodes.</param>
public sealed record NetworkArea(int[] Substations, int[] Nodes, int[] Switches);
