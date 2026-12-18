using System.Numerics;

namespace SmartGrid.Core;

/// <summary>What a plan has to reckon with besides the switch positions.</summary>
/// <param name="Loads">Demand expected for as long as the plan is needed.</param>
/// <param name="ManualTaps">Per substation, true when its tap changer does not regulate by itself.</param>
/// <param name="Targets">Busbar voltage that the regulators hold, null for the usual one.</param>
/// <param name="SupplyClosed">Positions in the 110 and 35 kV network, null when the model has none.</param>
public sealed record PlanConditions(BusLoads Loads, int[] Taps, bool[]? ManualTaps = null, double[]? Targets = null,
    bool[]? SupplyClosed = null, int[]? SupplyTaps = null)
{
    /// <summary>
    /// Per substation, the loading in percent that its transformer may carry for as long as a plan is needed, from the
    /// temperature of its oil; null or 100 where nothing is measured.
    /// </summary>
    public double[]? TransformerAllowed { get; init; }
}

/// <summary>
/// Limits of the 10 and 20 kV network together with the 110 and 35 kV network above it. Moving load to another
/// substation lowers the voltage that substation gets and loads the lines to it. Belongs to one calculation.
/// </summary>
public sealed class PlanLimits
{
    /// <summary>Change of a supply voltage that is worth another calculation of the substation.</summary>
    private const double SupplyStepPu = 0.001;
    /// <summary>An element that is overloaded anyway is not the plan's fault, unless the plan adds more than this.</summary>
    private const double TolerancePercent = 0.5;

    private readonly GridModel _model;
    private readonly PlanConditions _conditions;
    private readonly SupplySolver? _solver;
    private readonly SupplyFlowResult? _base;
    private readonly double[] _kw, _kvar;

    /// <summary>Expected demand with the supply voltages it leads to before the plan.</summary>
    public BusLoads Loads { get; }

    /// <param name="topology">The whole network as it is expected to be without the plan.</param>
    public PlanLimits(GridModel model, Topology topology, PlanConditions conditions)
    {
        (_model, _conditions, Loads) = (model, conditions, conditions.Loads);
        (_kw, _kvar) = (new double[model.Substations.Count], new double[model.Substations.Count]);
        if (model.Supply is null || conditions is not { SupplyClosed: { } closed, SupplyTaps: { } taps }) return;
        for (var bus = 0; bus < model.Buses.Count; bus++)
        {
            if (topology.NodeSubstation[bus] is not (>= 0 and var s)) continue;
            _kw[s] += Loads.Kw[bus];
            _kvar[s] += Loads.Kvar[bus];
        }
        var solver = new SupplySolver(model);
        var flow = solver.Solve(closed, taps, _kw, _kvar);
        // Without a solution the voltage is taken as nominal, the same as in the calculation of the present state.
        if (!flow.Converged) return;
        (_solver, _base) = (solver, flow);
        Loads = Loads with { SupplyPu = Voltages(flow) };
    }

    // ---- protection ------------------------------------------------------------------------------

    private Complex[]? _sources;
    private ProtectionStudy.Baseline? _baseline;
    /// <summary>See <see cref="ProtectionStudy.Sources"/>.</summary>
    internal Complex[] Sources => _sources ??= ProtectionStudy.Sources(_model, _conditions.SupplyClosed);

    /// <summary>
    /// How far the protection of some feeders is from what a plan may leave behind: every short circuit has to be seen,
    /// and the load must not look like one. Zero when all is well or the settings are not known.
    /// </summary>
    /// <param name="part">When <paramref name="model"/> is only a part of the network.</param>
    internal double Unprotected(GridModel model, Topology topology, PowerFlowResult flow, int substation, Func<int, bool> feeder, NetworkPart? part = null)
    {
        if (model.Protections.Count == 0) return 0;
        _baseline ??= new ProtectionStudy.Baseline(_model, _conditions.Loads, Sources);
        var currents = ProtectionStudy.Currents(model, topology, part is null ? Sources : [.. part.Substations.Select(s => Sources[s])]);
        var worst = 0.0;
        foreach (var (sw, node) in ProtectionStudy.Weakest(topology, currents, n => topology.NodeSubstation[n] == substation && topology.NodeFeeder[n] is >= 0 and var f && feeder(f)))
        {
            if (model.ProtectionOf(sw) is not { } p) continue;
            var (sensitivity, load) = _baseline.Of(part?.Switches[sw] ?? sw);
            worst = Math.Max(worst, Math.Max(sensitivity * p.PickupA / currents.MinA[node] - 1, flow.CurrentA[model.Switches[sw].Branch] / p.PickupA / load - 1));
        }
        return worst;
    }

    /// <summary>The loading that a transformer of the whole network may carry, in percent of its rating.</summary>
    internal double Allowed(int substation) =>
        _conditions.TransformerAllowed is { } allowed && substation < allowed.Length && allowed[substation] > 0 ? allowed[substation] : 100;

    /// <summary>There is no network above the substations, or it has no solution.</summary>
    internal bool IsSupplyIdeal => _solver is null;

    private static double[] Voltages(SupplyFlowResult flow) => [.. flow.SupplyPu.Select(v => v > 0 ? v : 1)];

    /// <summary>Solves one substation of the whole network, or of a part whose substations are <paramref name="names"/>.</summary>
    /// <param name="taps">Where the regulators begin, the present position by default.</param>
    internal PowerFlowResult Solve(GridModel model, Topology topology, BusLoads loads, int substation, int[]? names = null, int[]? taps = null) =>
        VoltageRegulator.SolveSettled(model, topology, loads, taps ?? Of(_conditions.Taps, names)!, Of(_conditions.ManualTaps, names), substation, targets: Of(_conditions.Targets, names));

    /// <summary>Taps once the regulators have followed the expected demand.</summary>
    internal int[] Settle(GridModel model, Topology topology, BusLoads loads, int[] names)
    {
        var taps = (int[])Of(_conditions.Taps, names)!.Clone();
        var (manual, targets) = (Of(_conditions.ManualTaps, names), Of(_conditions.Targets, names));
        for (var i = 0; i < 2 * PowerFlow.MaxTap; i++)
            if (PowerFlow.Solve(model, topology, loads, taps) is not { Converged: true } flow || !VoltageRegulator.Step(model, flow, taps, manual, targets, topology)) break;
        return taps;
    }

    private static T[]? Of<T>(T[]? values, int[]? names) => values is null || names is null ? values : [.. names.Select(s => values[s])];

    /// <summary>The supply network once these substations draw something else.</summary>
    /// <returns>The worst loading that the change is to blame for, zero when there is none, and the new supply voltages.</returns>
    internal (double Overload, double[]? SupplyPu) Supply(IEnumerable<(int Substation, double Kw, double Kvar)> demand)
    {
        if (_solver is null) return (0, null);
        var (kw, kvar) = ((double[])_kw.Clone(), (double[])_kvar.Clone());
        foreach (var d in demand) (kw[d.Substation], kvar[d.Substation]) = (d.Kw, d.Kvar);
        var flow = _solver.Solve(_conditions.SupplyClosed!, _base!.Taps, kw, kvar);
        if (!flow.Converged) return (double.PositiveInfinity, null);
        var overload = 0.0;
        foreach (var e in _model.Supply!.Elements)
        {
            // The transformer of a substation is checked with its own network.
            if (e.Kind == SupplyKind.Substation) continue;
            var loading = flow.LoadingPercent[e.Index];
            if (loading > SwitchingPlanner.MaxLoadingPercent && loading > _base.LoadingPercent[e.Index] + TolerancePercent) overload = Math.Max(overload, loading);
        }
        return (overload, Voltages(flow));
    }

    internal static bool Differs(double[]? a, double[]? b, int substation) =>
        a is not null && Math.Abs(a[substation] - (b?[substation] ?? 1)) > SupplyStepPu;

    /// <summary>Demand of every substation that <paramref name="topology"/> was traced from.</summary>
    internal static (double[] Kw, double[] Kvar) Demand(GridModel model, Topology topology, BusLoads loads)
    {
        var (kw, kvar) = (new double[model.Substations.Count], new double[model.Substations.Count]);
        foreach (var node in topology.Order)
        {
            if (model.IsBranchNode(node)) continue;
            kw[topology.NodeSubstation[node]] += loads.Kw[node];
            kvar[topology.NodeSubstation[node]] += loads.Kvar[node];
        }
        return (kw, kvar);
    }

    /// <summary>Worst loading and voltage on the feeders at the given nodes after a plan. Without nodes it is the whole traced network.</summary>
    /// <param name="after">Traced from <paramref name="substations"/> only.</param>
    /// <param name="protect">Also judges the protection of those feeders, see <see cref="Unprotected"/>.</param>
    public (double Loading, double Voltage, bool Converged, double Highest, double Unprotected) After(Topology after, IReadOnlyCollection<int> substations, IReadOnlyList<int> nodes, bool protect = false)
    {
        var feeders = nodes.Select(n => after.NodeFeeder[n]).ToHashSet();
        var concerned = nodes.Count > 0 ? nodes.Select(n => after.NodeSubstation[n]).ToHashSet() : after.NodeSubstation.Where(s => s >= 0).ToHashSet();
        var flows = concerned.ToDictionary(s => s, s => Solve(_model, after, Loads, s));
        var overload = 0.0;
        if (_solver is not null)
        {
            var (kw, kvar) = Demand(_model, after, Loads);
            foreach (var (s, flow) in flows) (kw[s], kvar[s]) = DemandOf(flow, _model.Substations[s]);
            (overload, var supply) = Supply(substations.Select(s => (s, kw[s], kvar[s])));
            foreach (var s in concerned) if (Differs(supply, Loads.SupplyPu, s)) flows[s] = Solve(_model, after, Loads with { SupplyPu = supply }, s);
        }
        var result = (Loading: overload, Voltage: double.PositiveInfinity, Converged: double.IsFinite(overload), Highest: double.NegativeInfinity, Unprotected: 0.0);
        foreach (var (substation, flow) in flows)
        {
            var (loading, voltage, highest) = Worst(_model, after, flow, f => nodes.Count == 0 || feeders.Contains(f), substation, Allowed(substation));
            result = (Math.Max(result.Loading, loading), Math.Min(result.Voltage, voltage), result.Converged && flow.Converged, Math.Max(result.Highest, highest),
                protect ? Math.Max(result.Unprotected, Unprotected(_model, after, flow, substation, f => nodes.Count == 0 || feeders.Contains(f))) : 0);
        }
        return result;
    }

    /// <summary>What the substation draws from the network above, with the reactive loss of its transformer.</summary>
    internal static (double Kw, double Kvar) DemandOf(PowerFlowResult flow, Substation s)
    {
        var (kw, kvar) = (flow.SubstationKw[s.Index], flow.SubstationKvar[s.Index]);
        return (kw, kvar + (kw * kw + kvar * kvar) / 1e6 / s.RatedMva * s.ShortCircuitPercent / 100 * 1000);
    }

    /// <param name="allowed">What the transformer may carry, in percent of its rating: its loading is judged against that.</param>
    internal static (double Loading, double Voltage, double Highest) Worst(GridModel model, Topology topology, PowerFlowResult flow, Func<int, bool> feeder, int substation, double allowed = 100)
    {
        double loading = flow.SubstationLoadingPercent[substation] * 100 / allowed, voltage = double.PositiveInfinity, highest = double.NegativeInfinity;
        foreach (var node in topology.Order)
        {
            if (topology.NodeSubstation[node] != substation || (topology.NodeFeeder[node] is var f && f >= 0 && !feeder(f))) continue;
            if (model.IsBranchNode(node)) loading = Math.Max(loading, flow.LoadingPercent[model.BranchOfNode(node)]);
            else (voltage, highest) = (Math.Min(voltage, flow.VoltagePu[node]), Math.Max(highest, flow.VoltagePu[node]));
        }
        return (loading, voltage, highest);
    }
}
