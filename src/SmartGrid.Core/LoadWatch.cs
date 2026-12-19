namespace SmartGrid.Core;

public enum OverloadKind { Line, Transformer, Voltage }

/// <summary>An element that will be past its limit if nothing is switched.</summary>
/// <param name="Element">Identifier of the cable or station, or the name of the substation.</param>
/// <param name="Place">The feeder, empty for a transformer.</param>
/// <param name="Value">The worst value in the period: loading in percent, or voltage in per unit.</param>
/// <param name="At">When the limit is passed for the first time.</param>
/// <param name="Root">The node that a plan against it is made for: the beginning of the feeder, or the busbar of the substation.</param>
public sealed record ExpectedOverload(OverloadKind Kind, string Element, string Place, double Value, DateTime At, int Root)
{
    /// <summary>Why there is no plan against it.</summary>
    public string? Note { get; init; }

    public string Text => Kind switch
    {
        _ when !double.IsFinite(Value) => L($"{Element}: mreža ne može da prenese očekivanu potrošnju"),
        OverloadKind.Voltage => L($"napon stanice {Element} {Value * 100:0.0}%"),
        OverloadKind.Transformer => L($"opterećenje transformatora {Element} {Value:0}%"),
        _ => L($"opterećenje deonice {Element} {Value:0}%"),
    };
}

/// <summary>Looks for limits that the expected demand will exceed. Limits are the same as for a plan.</summary>
internal static class LoadWatch
{
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(30);

    /// <param name="conditions">With the highest demand in the whole period.</param>
    /// <returns>At most one for every feeder and one for every transformer, the earliest first.</returns>
    public static IReadOnlyList<ExpectedOverload> Find(GridModel model, Topology topology, PlanConditions conditions, DemandOutlook demand, DateTime from, TimeSpan horizon)
    {
        var limits = new PlanLimits(model, topology, conditions);
        // The highest demand of every station at once is more than there will ever be, so whatever holds then needs no second look.
        var suspects = Enumerable.Range(0, model.Substations.Count)
            .Where(s => topology.NodeSubstation[model.Substations[s].Bus] == s && !topology.Loops.Contains(s))
            .Where(s => Exceeded(model, topology, limits.Solve(model, topology, limits.Loads, s), s, limits.Allowed(s)).Count > 0).ToList();
        if (suspects.Count == 0) return [];

        var nodes = suspects.ToDictionary(s => s, _ => new Dictionary<int, ExpectedOverload>());
        // Now, every full half hour, and the end.
        for (DateTime? at = from; at is { } t; at = t == from + horizon ? null : new DateTime(Math.Min((t.Ticks / Step.Ticks + 1) * Step.Ticks, (from + horizon).Ticks), t.Kind))
        {
            var loads = demand.Peak(t, TimeSpan.Zero) with { SupplyPu = limits.Loads.SupplyPu };
            foreach (var s in suspects)
                foreach (var (root, found) in Exceeded(model, topology, limits.Solve(model, topology, loads, s), s, limits.Allowed(s)))
                    nodes[s][root] = !nodes[s].TryGetValue(root, out var old) ? found with { At = t }
                        : Severity(found) > Severity(old) ? found with { At = old.At } : old;
        }
        return [.. nodes.Values.SelectMany(n => n.Values).OrderBy(r => r.At).ThenByDescending(Severity)];
    }

    private static double Severity(ExpectedOverload x) => x.Kind == OverloadKind.Voltage ? (SwitchingPlanner.MinVoltagePu - x.Value) * 5 : 1 + x.Value / 100;

    /// <param name="allowed">What the transformer may carry for the hours of the watch, in percent of its rating, by the temperature of its oil.</param>
    private static Dictionary<int, ExpectedOverload> Exceeded(GridModel model, Topology topology, PowerFlowResult flow, int substation, double allowed = 100)
    {
        var found = new Dictionary<int, ExpectedOverload>();
        var source = model.Substations[substation];
        if (!flow.Converged)
        {
            found[source.Bus] = new(OverloadKind.Transformer, source.Name, "", double.PositiveInfinity, default, source.Bus);
            return found;
        }
        if (flow.SubstationLoadingPercent[substation] is var transformer && transformer > SwitchingPlanner.MaxLoadingPercent * allowed / 100)
            found[source.Bus] = new(OverloadKind.Transformer, source.Name, "", transformer, default, source.Bus);
        // Parents come first, so the beginning of a feeder is known before anything behind it.
        var roots = new Dictionary<int, int>();
        foreach (var node in topology.Order)
        {
            if (topology.NodeSubstation[node] != substation || topology.NodeFeeder[node] is not (>= 0 and var feeder)) continue;
            var root = roots.TryGetValue(feeder, out var known) ? known : roots[feeder] = node;
            ExpectedOverload? now = null;
            if (model.IsBranchNode(node))
            {
                var branch = model.BranchOfNode(node);
                if (flow.LoadingPercent[branch] is > SwitchingPlanner.MaxLoadingPercent and var loading)
                    now = new(OverloadKind.Line, model.Branches[branch].Id, model.Feeders[feeder].Id, loading, default, root);
            }
            else if (flow.VoltagePu[node] is < SwitchingPlanner.MinVoltagePu and var voltage)
                now = new(OverloadKind.Voltage, model.Buses[node].Id, model.Feeders[feeder].Id, voltage, default, root);
            if (now is not null && (!found.TryGetValue(root, out var old) || Severity(now) > Severity(old))) found[root] = now;
        }
        return found;
    }
}
