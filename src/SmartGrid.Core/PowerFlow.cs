using System.Numerics;

namespace SmartGrid.Core;

/// <summary>Net demand per busbar in kW / kvar. Generation is negative.</summary>
public sealed record BusLoads(double[] Kw, double[] Kvar);

public sealed class PowerFlowResult
{
    public required bool Converged { get; init; }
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
    public required double LossesKw { get; init; }

    public double MaxLineLoading => LoadingPercent.DefaultIfEmpty(0).Max();
    public double MaxSubstationLoading => SubstationLoadingPercent.DefaultIfEmpty(0).Max();
    public double MinVoltagePu => VoltagePu.Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Min();
    public double MaxVoltagePu => VoltagePu.Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Max();
}

/// <summary>
/// Balanced three-phase backward/forward sweep for radial networks with constant-power loads.
/// The 35 kV side is an ideal source; the transformer is a series reactance behind the tap ratio.
/// </summary>
public static class PowerFlow
{
    public const double TapStep = 0.015;
    public const int MaxTap = 8;
    private const int MaxIterations = 100;
    private const double ToleranceV = 0.01;

    /// <param name="onlySubstation">Solves just the part supplied from one substation. The rest is reported as without supply.</param>
    /// <param name="allowLoops">Solves the supply tree and ignores the switches that close a loop. The result is then only an estimate.</param>
    public static PowerFlowResult Solve(GridModel model, Topology topology, BusLoads loads, int[] taps, int? onlySubstation = null, bool allowLoops = false)
    {
        if (!topology.IsRadial && !allowLoops)
            throw new InvalidOperationException("The sweep solver needs a radial network.");

        var nominalPhaseV = model.NominalKv * 1000 / Math.Sqrt(3);
        var busCount = model.Buses.Count;
        var v = new Complex[busCount];
        var busCurrent = new Complex[busCount];      // current entering the bus from upstream
        var branchCurrent = new Complex[model.Branches.Count];

        // Busbars in supply order with the cable feeding each one.
        var order = new List<(int Bus, int Parent, int Branch)>();
        foreach (var node in topology.Order)
        {
            if (model.IsBranchNode(node) || (onlySubstation is { } only && topology.NodeSubstation[node] != only)) continue;
            var sw = topology.ParentSwitch[node];
            if (sw < 0) { order.Add((node, -1, -1)); continue; }
            var branch = model.Branches[model.Switches[sw].Branch];
            order.Add((node, branch.From == node ? branch.To : branch.From, branch.Index));
        }

        foreach (var (bus, _, _) in order) v[bus] = nominalPhaseV;

        var converged = false;
        for (var iteration = 0; iteration < MaxIterations && !converged; iteration++)
        {
            foreach (var (bus, _, _) in order)
                busCurrent[bus] = Complex.Conjugate(new Complex(loads.Kw[bus], loads.Kvar[bus]) * 1000 / (3 * v[bus]));

            for (var i = order.Count - 1; i >= 0; i--)
            {
                var (bus, parent, branch) = order[i];
                if (parent < 0) continue;
                branchCurrent[branch] = busCurrent[bus];
                busCurrent[parent] += busCurrent[bus];
            }

            var worst = 0.0;
            foreach (var (bus, parent, branch) in order)
            {
                Complex next;
                if (parent < 0)
                {
                    var s = model.Substations[topology.NodeSubstation[bus]];
                    var emf = nominalPhaseV * (1 + taps[s.Index] * TapStep);
                    next = emf - new Complex(0, s.ReactanceOhm(model.NominalKv)) * busCurrent[bus];
                }
                else
                {
                    next = v[parent] - Impedance(model.Branches[branch]) * branchCurrent[branch];
                }
                worst = Math.Max(worst, (next - v[bus]).Magnitude);
                v[bus] = next;
            }

            if (double.IsNaN(worst)) break;
            converged = worst < ToleranceV;
        }

        var voltage = new double[busCount];
        Array.Fill(voltage, double.NaN);
        var current = new double[model.Branches.Count];
        var loading = new double[model.Branches.Count];
        var flow = new double[model.Branches.Count];
        var subKw = new double[model.Substations.Count];
        var subKvar = new double[model.Substations.Count];
        var subLoading = new double[model.Substations.Count];
        var feederKw = new double[model.Feeders.Count];
        var losses = 0.0;

        foreach (var (bus, parent, index) in order)
        {
            voltage[bus] = v[bus].Magnitude / nominalPhaseV;
            if (parent < 0)
            {
                var s = model.Substations[topology.NodeSubstation[bus]];
                var power = 3 * v[bus] * Complex.Conjugate(busCurrent[bus]) / 1000;
                subKw[s.Index] = power.Real;
                subKvar[s.Index] = power.Imaginary;
                subLoading[s.Index] = power.Magnitude / (s.RatedMva * 1000) * 100;
                continue;
            }
            var branch = model.Branches[index];
            var amps = branchCurrent[index].Magnitude;
            current[index] = amps;
            loading[index] = amps / branch.Cable.AmpacityA * 100;
            losses += 3 * amps * amps * branch.Cable.ROhmPerKm * branch.LengthKm / 1000;
            var sending = (3 * v[parent] * Complex.Conjugate(branchCurrent[index]) / 1000).Real;
            flow[index] = branch.From == parent ? sending : -sending;
            if (model.Buses[parent].IsSource) feederKw[topology.NodeFeeder[bus]] = sending;
        }

        return new PowerFlowResult
        {
            Converged = converged, VoltagePu = voltage, CurrentA = current, LoadingPercent = loading,
            FlowKw = flow, SubstationKw = subKw, SubstationKvar = subKvar,
            SubstationLoadingPercent = subLoading, FeederKw = feederKw, LossesKw = losses,
        };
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
    public static bool Step(GridModel model, PowerFlowResult flow, int[] taps, bool[]? manual = null, double[]? targets = null)
    {
        var moved = false;
        foreach (var s in model.Substations)
        {
            if (manual?[s.Index] == true) continue;
            var error = flow.VoltagePu[s.Bus] - (targets?[s.Index] ?? TargetPu);
            if (error < -DeadbandPu && taps[s.Index] < PowerFlow.MaxTap) { taps[s.Index]++; moved = true; }
            else if (error > DeadbandPu && taps[s.Index] > -PowerFlow.MaxTap) { taps[s.Index]--; moved = true; }
        }
        return moved;
    }

    /// <summary>Solves the network with the taps where the regulators would finally settle.</summary>
    public static PowerFlowResult SolveSettled(GridModel model, Topology topology, BusLoads loads, int[] taps, bool[]? manual = null, int? onlySubstation = null, bool allowLoops = false)
    {
        var work = (int[])taps.Clone();
        var flow = PowerFlow.Solve(model, topology, loads, work, onlySubstation, allowLoops);
        for (var i = 0; i < 2 * PowerFlow.MaxTap && flow.Converged && Step(model, flow, work, manual); i++)
            flow = PowerFlow.Solve(model, topology, loads, work, onlySubstation, allowLoops);
        return flow;
    }
}
