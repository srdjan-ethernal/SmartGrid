using System.Numerics;

namespace SmartGrid.Core;

/// <summary>Net demand per busbar in kW / kvar. Generation is negative.</summary>
public sealed record BusLoads(double[] Kw, double[] Kvar)
{
    /// <summary>Per substation, voltage on the supply side of its transformer in per unit. Null means nominal everywhere.</summary>
    public double[]? SupplyPu { get; init; }
}

public sealed class PowerFlowResult
{
    public bool Converged => Array.TrueForAll(SubstationConverged, c => c);
    /// <summary>Per-unit voltage per busbar, NaN without supply.</summary>
    public required double[] VoltagePu { get; init; }
    public required double[] CurrentA { get; init; }
    public required double[] LoadingPercent { get; init; }
    /// <summary>Active power at the sending end, positive from the branch's From to its To.</summary>
    public required double[] FlowKw { get; init; }
    public required double[] SubstationKw { get; init; }
    public required double[] SubstationKvar { get; init; }
    public required double[] SubstationLoadingPercent { get; init; }
    public required double[] FeederKw { get; init; }
    public required double[] SubstationLossesKw { get; init; }
    public required bool[] SubstationConverged { get; init; }
    public double LossesKw => SubstationLossesKw.Sum();

    public double MaxLineLoading => LoadingPercent.DefaultIfEmpty(0).Max();
    public double MaxSubstationLoading => SubstationLoadingPercent.DefaultIfEmpty(0).Max();
    public double MinVoltagePu => VoltagePu.Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Min();
    public double MaxVoltagePu => VoltagePu.Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Max();
}

/// <summary>
/// Balanced three-phase backward/forward sweep for radial networks with constant-power loads.
/// The supply side of every substation is an ideal source at the voltage given in the loads, nominal by default; the
/// transformer is a series reactance behind the tap ratio. Every substation supplies busbars of its own voltage.
/// </summary>
public static class PowerFlow
{
    public const double TapStep = 0.015;
    public const int MaxTap = 8;
    private const int MaxIterations = 100;
    private const double ToleranceV = 0.01;
    /// <summary>Below this number of substations the work is done before other threads would begin.</summary>
    private const int ParallelFrom = 16;

    /// <param name="onlySubstation">Solves just the part supplied from one substation. The rest is reported as without supply.</param>
    /// <param name="allowLoops">Solves the supply tree and ignores the switches that close a loop. The result is then only an estimate.</param>
    public static PowerFlowResult Solve(GridModel model, Topology topology, BusLoads loads, int[] taps, int? onlySubstation = null, bool allowLoops = false) =>
        Solve(model, topology, loads, taps, onlySubstation is { } only ? new HashSet<int> { only } : null, null, allowLoops);

    /// <summary>
    /// Solves again only the given substations and takes the rest from <paramref name="previous"/>. Loads and taps of
    /// the others must be the same as then, and every substation that has lost or gained a busbar must be given.
    /// </summary>
    public static PowerFlowResult Update(GridModel model, Topology topology, BusLoads loads, int[] taps, PowerFlowResult previous,
        IReadOnlySet<int> changed, bool allowLoops = false) => Solve(model, topology, loads, taps, changed, previous, allowLoops);

    private static PowerFlowResult Solve(GridModel model, Topology topology, BusLoads loads, int[] taps, IReadOnlySet<int>? wanted, PowerFlowResult? previous, bool allowLoops)
    {
        if (!topology.IsRadial && !allowLoops)
            throw new InvalidOperationException("The sweep solver needs a radial network.");

        double[] From(double[]? values, int count) => values is null ? new double[count] : (double[])values.Clone();
        var (buses, branches, substations) = (model.Buses.Count, model.Branches.Count, model.Substations.Count);
        var result = new PowerFlowResult
        {
            VoltagePu = From(previous?.VoltagePu, buses), CurrentA = From(previous?.CurrentA, branches),
            LoadingPercent = From(previous?.LoadingPercent, branches), FlowKw = From(previous?.FlowKw, branches),
            SubstationKw = From(previous?.SubstationKw, substations), SubstationKvar = From(previous?.SubstationKvar, substations),
            SubstationLoadingPercent = From(previous?.SubstationLoadingPercent, substations), FeederKw = From(previous?.FeederKw, model.Feeders.Count),
            SubstationLossesKw = From(previous?.SubstationLossesKw, substations),
            SubstationConverged = previous is null ? [.. Enumerable.Repeat(true, substations)] : (bool[])previous.SubstationConverged.Clone(),
        };
        if (previous is null) Array.Fill(result.VoltagePu, double.NaN);
        else
        {
            foreach (var s in wanted!)
                result.SubstationKw[s] = result.SubstationKvar[s] = result.SubstationLoadingPercent[s] = result.SubstationLossesKw[s] = 0;
            bool Stays(int bus) => topology.NodeSubstation[bus] is >= 0 and var s && !wanted!.Contains(s);
            for (var bus = 0; bus < buses; bus++) if (!Stays(bus)) result.VoltagePu[bus] = double.NaN;
            foreach (var b in model.Branches)
                if (!Stays(b.From)) result.CurrentA[b.Index] = result.LoadingPercent[b.Index] = result.FlowKw[b.Index] = 0;
            foreach (var f in model.Feeders) if (wanted!.Contains(f.Substation)) result.FeederKw[f.Index] = 0;
        }

        // Busbars of every substation in supply order. What one substation supplies has no influence on another one.
        var place = new int[buses];
        var parts = new List<Supply>?[substations];
        foreach (var node in topology.Order)
        {
            var substation = topology.NodeSubstation[node];
            if (model.IsBranchNode(node) || (wanted is not null && !wanted.Contains(substation))) continue;
            var part = parts[substation] ??= [];
            place[node] = part.Count;
            if (topology.ParentSwitch[node] is not (>= 0 and var sw)) { part.Add(new(node, -1, -1)); continue; }
            var branch = model.Branches[model.Switches[sw].Branch];
            part.Add(new(node, place[branch.From == node ? branch.To : branch.From], branch.Index));
        }
        var work = Enumerable.Range(0, substations).Where(s => parts[s] is not null).ToList();
        if (work.Count < ParallelFrom) foreach (var s in work) Solve(model, topology, loads, taps, model.Substations[s], parts[s]!, result);
        else Parallel.ForEach(work, s => Solve(model, topology, loads, taps, model.Substations[s], parts[s]!, result));
        return result;
    }

    /// <param name="Parent">Place of the supplying busbar in the same list, -1 for the substation itself.</param>
    private readonly record struct Supply(int Bus, int Parent, int Branch);

    private static void Solve(GridModel model, Topology topology, BusLoads loads, int[] taps, Substation substation, List<Supply> order, PowerFlowResult result)
    {
        var kv = model.Kv(substation.Bus);
        var nominalPhaseV = kv * 1000 / Math.Sqrt(3);
        var emf = nominalPhaseV * (loads.SupplyPu?[substation.Index] ?? 1) * (1 + taps[substation.Index] * TapStep);
        var reactance = new Complex(0, substation.ReactanceOhm(kv));
        var v = new Complex[order.Count];
        var current = new Complex[order.Count];     // entering the busbar from upstream
        var impedance = new Complex[order.Count];
        for (var i = 0; i < order.Count; i++)
        {
            v[i] = nominalPhaseV;
            if (order[i].Branch >= 0) impedance[i] = Impedance(model.Branches[order[i].Branch]);
        }

        var converged = false;
        for (var iteration = 0; iteration < MaxIterations && !converged; iteration++)
        {
            for (var i = 0; i < order.Count; i++)
                current[i] = Complex.Conjugate(new Complex(loads.Kw[order[i].Bus], loads.Kvar[order[i].Bus]) * 1000 / (3 * v[i]));
            for (var i = order.Count - 1; i > 0; i--) current[order[i].Parent] += current[i];

            var worst = 0.0;
            for (var i = 0; i < order.Count; i++)
            {
                var next = order[i].Parent < 0 ? emf - reactance * current[i] : v[order[i].Parent] - impedance[i] * current[i];
                worst = Math.Max(worst, (next - v[i]).Magnitude);
                v[i] = next;
            }
            if (double.IsNaN(worst)) break;
            converged = worst < ToleranceV;
        }

        var losses = 0.0;
        for (var i = 0; i < order.Count; i++)
        {
            var (bus, parent, index) = order[i];
            result.VoltagePu[bus] = v[i].Magnitude / nominalPhaseV;
            if (parent < 0)
            {
                var power = 3 * v[i] * Complex.Conjugate(current[i]) / 1000;
                result.SubstationKw[substation.Index] = power.Real;
                result.SubstationKvar[substation.Index] = power.Imaginary;
                result.SubstationLoadingPercent[substation.Index] = power.Magnitude / (substation.RatedMva * 1000) * 100;
                continue;
            }
            var branch = model.Branches[index];
            var amps = current[i].Magnitude;
            result.CurrentA[index] = amps;
            result.LoadingPercent[index] = amps / branch.Cable.AmpacityA * 100;
            losses += 3 * amps * amps * branch.Cable.ROhmPerKm * branch.LengthKm / 1000;
            var sending = (3 * v[parent] * Complex.Conjugate(current[i]) / 1000).Real;
            result.FlowKw[index] = branch.From == order[parent].Bus ? sending : -sending;
            // A feeder starts at its head breaker, which is not always at the substation that supplies it now.
            if (model.FeederOfHead(branch.From == order[parent].Bus ? branch.SwitchFrom : branch.SwitchTo) is >= 0 and var feeder) result.FeederKw[feeder] = sending;
        }
        result.SubstationLossesKw[substation.Index] = losses;
        result.SubstationConverged[substation.Index] = converged;
    }

    private static Complex Impedance(Branch b) =>
        new(b.Cable.ROhmPerKm * b.LengthKm, b.Cable.XOhmPerKm * b.LengthKm);
}

/// <summary>Automatic voltage regulator of the on-load tap changers.</summary>
public static class VoltageRegulator
{
    public const double TargetPu = 1.03;
    /// <summary>Must exceed half a tap step, otherwise the regulator hunts.</summary>
    public const double DeadbandPu = 0.010;

    /// <summary>Moves each automatic tap at most one step. Returns true when a tap moved.</summary>
    /// <param name="targets">Voltage to hold per substation, in per unit.</param>
    /// <param name="topology">When given, a substation whose busbar is supplied by another one (through a coupler) is left alone.</param>
    public static bool Step(GridModel model, PowerFlowResult flow, int[] taps, bool[]? manual = null, double[]? targets = null, Topology? topology = null)
    {
        var moved = false;
        foreach (var s in model.Substations)
        {
            if (manual?[s.Index] == true || (topology is not null && topology.NodeSubstation[s.Bus] != s.Index)) continue;
            var error = flow.VoltagePu[s.Bus] - (targets?[s.Index] ?? TargetPu);
            if (error < -DeadbandPu && taps[s.Index] < PowerFlow.MaxTap) { taps[s.Index]++; moved = true; }
            else if (error > DeadbandPu && taps[s.Index] > -PowerFlow.MaxTap) { taps[s.Index]--; moved = true; }
        }
        return moved;
    }

    /// <summary>Solves the network with the taps where the regulators would finally settle.</summary>
    public static PowerFlowResult SolveSettled(GridModel model, Topology topology, BusLoads loads, int[] taps, bool[]? manual = null, int? onlySubstation = null, bool allowLoops = false, double[]? targets = null)
    {
        var work = (int[])taps.Clone();
        var flow = PowerFlow.Solve(model, topology, loads, work, onlySubstation, allowLoops);
        for (var i = 0; i < 2 * PowerFlow.MaxTap && flow.Converged && Step(model, flow, work, manual, targets, topology); i++)
            flow = PowerFlow.Solve(model, topology, loads, work, onlySubstation, allowLoops);
        return flow;
    }
}
