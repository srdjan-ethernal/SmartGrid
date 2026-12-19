using System.Text.Json.Serialization;

namespace SmartGrid.Core;

public enum SupplyOutageKind
{
    /// <summary>The transformer of a medium-voltage substation, for example 35/10 kV.</summary>
    Substation,
    /// <summary>A line of the 110 or 35 kV network.</summary>
    Line,
    /// <summary>A transformer of the 110 or 35 kV network, for example 110/35 kV.</summary>
    Transformer,
}

/// <summary>One element above the feeders out of service at the highest demand of the period.</summary>
/// <param name="Lost">Substations left without supply right after the outage.</param>
/// <param name="SupplySwitching">Switches of the 110 and 35 kV network that bring supply back, remote ones first.</param>
/// <param name="CustomersOff">Customers of the substations in <paramref name="Lost"/>: without supply right after the outage.</param>
/// <param name="WaitRemote">Still without supply after remote switching in both networks.</param>
/// <param name="WaitCrew">Still without supply after the crews have switched too. They wait for the repair.</param>
/// <param name="SupplyLoading">The worst loading in the 110 and 35 kV network afterwards, zero when there is no such network.</param>
public sealed record SupplyContingency(SupplyOutageKind Kind, string Element, string Name, IReadOnlyList<string> Lost, IReadOnlyList<string> SupplySwitching,
    int CustomersOff, int WaitRemote, int WaitCrew, double KwOff, double KwRemote, double KwCrew, bool Limited, int Steps,
    double SupplyLoading, string? SupplyOverloaded)
{
    [JsonIgnore] public ContingencyOutcome Outcome => WaitCrew > 0 ? ContingencyOutcome.Lost : WaitRemote > 0 ? ContingencyOutcome.Crew : ContingencyOutcome.Remote;
    /// <summary>Everybody has supply, but some line or transformer above carries more than it may.</summary>
    [JsonIgnore] public bool Overloaded => SupplyLoading > SwitchingPlanner.MaxLoadingPercent;
}

/// <summary>
/// N-1 above the feeders: the transformer of every substation, and every line and transformer of the 110 and 35 kV network,
/// out of service one at a time. First the supply network is switched, remote switches first; what is still without supply
/// goes over to the neighbouring substations through the ties of the medium voltage network, the same way as after a fault.
/// </summary>
public static class SupplyContingencyStudy
{
    private static readonly ParallelOptions Half = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <summary>What is checked: every substation and every line and transformer of the supply network.</summary>
    public static int Count(GridModel model) => model.Substations.Count
        + (model.Supply?.Elements.Count(e => e.Kind is SupplyKind.Line or SupplyKind.Transformer) ?? 0);

    public static IReadOnlyList<SupplyContingency> Run(GridModel model, PlanConditions conditions, DateTime from, Action<int, int>? progress = null)
    {
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var net = model.Supply;
        var items = new List<(SupplyOutageKind Kind, string Id, string Name, int[] Switches)>();
        foreach (var s in model.Substations)
        {
            var element = net?.ElementOf(s.Index) ?? -1;
            items.Add((SupplyOutageKind.Substation, element >= 0 ? net!.Elements[element].Id : model.Buses[s.Bus].Id, L($"transformator {s.Name}"),
                element >= 0 ? [.. net!.Elements[element].SwitchIndexes] : []));
        }
        if (net is not null)
            foreach (var e in net.Elements.Where(e => e.Kind is SupplyKind.Line or SupplyKind.Transformer))
                items.Add((e.Kind == SupplyKind.Line ? SupplyOutageKind.Line : SupplyOutageKind.Transformer, e.Id,
                    e.Kind == SupplyKind.Line ? L($"vod {e.Id}") : L($"transformator {e.Id} u {net.Buses[e.From].Place}"), [.. e.SwitchIndexes]));

        var results = new SupplyContingency[items.Count];
        var done = 0;
        Parallel.For(0, items.Count, Half, i =>
        {
            var (kind, id, name, switches) = items[i];
            var substation = kind == SupplyOutageKind.Substation ? model.Substations[i].Index : -1;
            results[i] = One(model, closed, normal, conditions, from, kind, id, name, switches, substation);
            progress?.Invoke(Interlocked.Increment(ref done), items.Count);
        });
        return [.. results.OrderByDescending(r => r.WaitCrew).ThenByDescending(r => r.Overloaded).ThenByDescending(r => r.WaitRemote)
            .ThenByDescending(r => r.CustomersOff).ThenBy(r => r.Element)];
    }

    /// <param name="switches">Switches of the supply network that the outage opens.</param>
    /// <param name="substation">The substation whose own transformer is out, -1 for an element of the supply network.</param>
    public static SupplyContingency One(GridModel model, bool[] closed, Topology normal, PlanConditions conditions, DateTime from,
        SupplyOutageKind kind, string id, string name, int[] switches, int substation)
    {
        var net = model.Supply;
        var start = net is null ? null : (bool[])(conditions.SupplyClosed ?? net.NormalState()).Clone();
        if (start is not null) foreach (var sw in switches) start[sw] = false;
        var banned = switches.ToHashSet();
        bool[] Available(bool[]? supply)
        {
            var available = supply is null ? [.. model.Substations.Select(_ => true)] : SupplyTopology.Trace(net!, supply).Available(model);
            if (substation >= 0) available[substation] = false;
            return available;
        }
        var lostNow = Lost(Available(start));
        var lostSet = lostNow.ToHashSet();
        var core = normal.Order.Where(n => normal.IsLive(n) && lostSet.Contains(normal.NodeSubstation[n]) && !IsSourceBus(model, n)).ToArray();
        int Customers(IEnumerable<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers);
        double Kw(IEnumerable<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => conditions.Loads.Kw[n]);

        // Remote switching in both networks, then the crews from what that has left.
        var mv = (bool[])closed.Clone();
        foreach (var f in model.Feeders.Where(f => lostSet.Contains(f.Substation))) mv[f.HeadSwitch] = false;
        var bans = new string?[model.Switches.Count];
        var (steps, limited) = (0, false);
        var supplySteps = new List<string>();
        var supply = start;
        var waits = new (int Customers, double Kw)[2];
        for (var stage = 0; stage < 2; stage++)
        {
            var manual = stage == 1;
            if (supply is not null && Lost(Available(supply)).Count > 0)
            {
                var (after, added) = SwitchSupply(model, supply, banned, remoteOnly: !manual, Available, Demand(model, normal, conditions.Loads), conditions.SupplyTaps);
                supply = after;
                supplySteps.AddRange(added);
            }
            var available = Available(supply);
            var sources = Enumerable.Range(0, model.Substations.Count).Where(s => available[s]).ToArray();
            // A substation that has supply again takes its feeders back when their breakers close.
            var left = Topology.Trace(model, mv, sources);
            int[] dark = [.. core.Where(n => !left.IsLive(n))];
            if (dark.Length > 0 && sources.Length > 0)
            {
                var scope = PlanScope.Around(model, left, dark);
                var reach = scope.Substations.Union(sources.Where(lostSet.Contains)).Order().ToArray();
                if (reach.Length > 0)
                {
                    scope = scope with { Substations = reach };
                    var stageConditions = conditions with { SupplyClosed = supply ?? conditions.SupplyClosed };
                    var plan = SwitchingPlanner.Restore(model, scope, mv, bans, new HashSet<int>(), new PlanLimits(model, left, stageConditions),
                        manual, 0, from, SwitchingPlanner.QuickSearch);
                    foreach (var step in plan.Steps) mv[step.Switch] = step.Close;
                    steps += plan.Steps.Count;
                    limited |= plan.Limited;
                    left = Topology.Trace(model, mv, sources);
                }
            }
            var waiting = core.Where(n => !left.IsLive(n)).ToList();
            waits[stage] = (Customers(waiting), Kw(waiting));
        }

        var (loading, overloaded) = (0.0, (string?)null);
        if (supply is not null && conditions.SupplyTaps is { } taps)
        {
            var finalAvailable = Available(supply);
            var final = Topology.Trace(model, mv, Enumerable.Range(0, model.Substations.Count).Where(s => finalAvailable[s]));
            var (kw, kvar) = Demand(model, final, conditions.Loads);
            var flow = new SupplySolver(model).Solve(supply, taps, kw, kvar);
            if (!flow.Converged) (loading, overloaded) = (double.PositiveInfinity, L("proračun mreže 110 i 35 kV nema rešenje"));
            else if (net!.Elements.Where(e => e.Kind != SupplyKind.Substation).MaxBy(e => flow.LoadingPercent[e.Index]) is { } worst)
                (loading, overloaded) = (flow.LoadingPercent[worst.Index], flow.LoadingPercent[worst.Index] > SwitchingPlanner.MaxLoadingPercent ? worst.Id : null);
        }
        return new(kind, id, name, [.. lostNow.Select(s => model.Substations[s].Name)], supplySteps, Customers(core), waits[0].Customers, waits[1].Customers,
            Kw(core), waits[0].Kw, waits[1].Kw, limited, steps + supplySteps.Count, loading, overloaded);

        static List<int> Lost(bool[] available) => [.. Enumerable.Range(0, available.Length).Where(s => !available[s])];
    }

    private static bool IsSourceBus(GridModel model, int node) => !model.IsBranchNode(node) && model.Buses[node].IsSource;

    /// <summary>What every substation draws when the feeders are supplied as in <paramref name="topology"/>.</summary>
    private static (double[] Kw, double[] Kvar) Demand(GridModel model, Topology topology, BusLoads loads)
    {
        var (kw, kvar) = (new double[model.Substations.Count], new double[model.Substations.Count]);
        foreach (var b in model.Buses)
            if (topology.NodeSubstation[b.Index] is >= 0 and var s) (kw[s], kvar[s]) = (kw[s] + loads.Kw[b.Index], kvar[s] + loads.Kvar[b.Index]);
        return (kw, kvar);
    }

    /// <summary>
    /// Closes open switches of the supply network one at a time, each time the one that brings the most substations back
    /// without overloading anything, as long as one does.
    /// </summary>
    private static (bool[] Closed, List<string> Steps) SwitchSupply(GridModel model, bool[] start, HashSet<int> banned, bool remoteOnly,
        Func<bool[], bool[]> available, (double[] Kw, double[] Kvar) demand, int[]? taps)
    {
        var net = model.Supply!;
        var solver = taps is null ? null : new SupplySolver(model);
        var closed = (bool[])start.Clone();
        var steps = new List<string>();
        while (available(closed).Count(a => !a) is > 0 and var lost)
        {
            (int Switch, int Gain, double Loading)? best = null;
            foreach (var sw in net.Switches)
            {
                if (closed[sw.Index] || !sw.IsOperable || banned.Contains(sw.Index) || remoteOnly && !sw.Remote) continue;
                var trial = (bool[])closed.Clone();
                trial[sw.Index] = true;
                var gain = lost - available(trial).Count(a => !a);
                if (gain <= 0) continue;
                var loading = Loading(trial);
                if (loading > SwitchingPlanner.MaxLoadingPercent) continue;
                if (best is not { } b || gain > b.Gain || gain == b.Gain && loading < b.Loading) best = (sw.Index, gain, loading);
            }
            if (best is not { } chosen) break;
            closed[chosen.Switch] = true;
            steps.Add(net.Switches[chosen.Switch].Id);
        }
        return (closed, steps);

        double Loading(bool[] trial)
        {
            if (solver is null) return 0;
            var flow = solver.Solve(trial, taps!, demand.Kw, demand.Kvar);
            return flow.Converged ? net.Elements.Where(e => e.Kind != SupplyKind.Substation).Select(e => flow.LoadingPercent[e.Index]).DefaultIfEmpty(0).Max() : double.PositiveInfinity;
        }
    }
}
