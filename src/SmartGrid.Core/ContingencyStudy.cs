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
        return [.. Sections(model, normal).Where(s => feeders.Contains(s.Feeder))
            .Select(s => One(model, closed, normal, conditions, from, s.Feeder, s.Nodes)).OfType<Contingency>()];
    }

    public static ContingencyResult Run(GridModel model, PlanConditions conditions, DateTime from, TimeSpan period, Action<int, int>? progress = null)
    {
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var sections = Sections(model, normal);
        var faults = new Contingency?[sections.Count];
        var done = 0;
        Parallel.For(0, sections.Count, Half, i =>
        {
            faults[i] = One(model, closed, normal, conditions, from, sections[i].Feeder, sections[i].Nodes);
            progress?.Invoke(Interlocked.Increment(ref done), sections.Count);
        });
        return new(from, period, [.. faults.OfType<Contingency>().OrderByDescending(f => f.WaitCrew).ThenByDescending(f => f.WaitRemote).ThenBy(f => f.FeederId).ThenBy(f => f.First)]);
    }

    /// <summary>The breaker at the head of the feeder trips, then the same two steps as in the engine: remote control, and crews from what that has left.</summary>
    public static Contingency? One(GridModel model, bool[] closed, Topology normal, PlanConditions conditions, DateTime from, int feeder, HashSet<int> section)
    {
        var tripped = (bool[])closed.Clone();
        tripped[model.Feeders[feeder].HeadSwitch] = false;
        var off = Topology.Trace(model, tripped);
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
            : branches.Count <= 3 ? string.Join(", ", branches) : $"{string.Join(", ", branches.Take(3))} i još {branches.Count - 3}";
        var first = normal.Order.First(section.Contains);
        return new(feeder, model.Feeders[feeder].Id, first, name, [.. stations.Select(b => b.Id)], stations.Sum(b => b.Customers),
            core.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers), remote, crew, remoteKw, crewKw, limited, steps);

        (int Customers, double Kw) Restore(bool allowManual)
        {
            var left = Topology.Trace(model, tripped);
            int[] dark = [.. core.Where(n => !left.IsLive(n))];
            if (dark.Length > 0)
            {
                var plan = SwitchingPlanner.Restore(model, PlanScope.Around(model, left, dark), tripped, bans, section, new PlanLimits(model, left, conditions),
                    allowManual, 0, from, SwitchingPlanner.QuickSearch);
                foreach (var step in plan.Steps) tripped[step.Switch] = step.Close;
                steps += plan.Steps.Count;
                limited |= plan.Limited;
                left = Topology.Trace(model, tripped);
            }
            var waiting = core.Where(n => !left.IsLive(n) && !section.Contains(n) && !model.IsBranchNode(n)).ToList();
            return (waiting.Sum(n => model.Buses[n].Customers), waiting.Sum(n => conditions.Loads.Kw[n]));
        }
    }
}
