using System.Numerics;

namespace SmartGrid.Core;

public enum FaultType { ThreePhase, TwoPhase }

/// <summary>A place on a section where a fault would give the measured current.</summary>
/// <param name="FromBus">The end of the section nearer to the substation.</param>
/// <param name="AlongKm">From that end.</param>
/// <param name="DistanceKm">From the substation, along the cables.</param>
/// <param name="Exact">The measured current falls on this section; otherwise only its uncertainty does.</param>
/// <param name="InZone">In the part that the system has isolated as faulty.</param>
public sealed record FaultSpot(int Branch, string Section, string FromBus, string ToBus, double LengthKm, double AlongKm, double DistanceKm,
    double NearA, double FarA, bool Exact, bool InZone);

/// <param name="ImpedanceOhm">From the source to the fault, by the measured current.</param>
public sealed record FaultLocation(string Feeder, double MeasuredA, FaultType Type, double ImpedanceOhm, double HeadA, double EndA,
    IReadOnlyList<FaultSpot> Spots);

/// <summary>
/// Where on a feeder a short circuit gave the current that the protection measured. The current falls with the impedance between
/// the source and the fault, which grows along every path from the substation; on each path there is therefore one place that
/// fits, and a feeder with branches has as many candidates as branches. Fault resistance and the load are left out, so the fault
/// is usually a little nearer than calculated; <see cref="Uncertainty"/> covers that and the error of the measurement.
/// </summary>
public static class FaultLocator
{
    public const double Uncertainty = 0.10;
    public const int MostSpots = 30;

    /// <param name="zone">Nodes that the system has isolated as faulty; empty when it is not known.</param>
    /// <param name="lineFactor">
    /// Where the faults that crews found were, against the calculation: 0.9 when they were 10% nearer. The cables of the feeder
    /// count as that much longer in ohms, which takes in wrong cable data and the usual resistance of the fault.
    /// </param>
    public static FaultLocation? Locate(GridModel model, Topology topology, Complex[] sources, int feeder, double measuredA, FaultType type, IReadOnlySet<int> zone,
        double lineFactor = 1)
    {
        var ohms = lineFactor is > 0 and var f0 && double.IsFinite(f0) ? 1 / f0 : 1;
        if (!(measuredA > 0) || !double.IsFinite(measuredA)) return null;
        var head = model.Switches[model.Feeders[feeder].HeadSwitch];
        var substation = topology.NodeSubstation[head.Bus];
        if (substation < 0) return null;
        var volts = model.Kv(model.Substations[substation].Bus) * 1000;
        double Amps(double ohm) => ohm <= 0 ? double.PositiveInfinity : volts / ((type == FaultType.ThreePhase ? Math.Sqrt(3) : 2) * ohm);
        var target = volts / ((type == FaultType.ThreePhase ? Math.Sqrt(3) : 2) * measuredA);
        var (low, high) = (target * (1 - Uncertainty), target * (1 + Uncertainty));

        var n = model.NodeCount;
        var (z, km) = (new Complex[n], new double[n]);
        var spots = new List<FaultSpot>();
        var deepest = 0.0;
        foreach (var node in topology.Order)
        {
            if (topology.NodeSubstation[node] != substation) continue;
            if (topology.ParentSwitch[node] is not (>= 0 and var sw)) { z[node] = sources[substation]; continue; }
            var parent = model.OtherNode(sw, node);
            (z[node], km[node]) = (z[parent], km[parent]);
            if (!model.IsBranchNode(node) || topology.NodeFeeder[node] != feeder) continue;
            var b = model.Branches[model.BranchOfNode(node)];
            var step = new Complex(b.Cable.ROhmPerKm * b.LengthKm, b.Cable.XOhmPerKm * b.LengthKm) * ohms;
            var (near, far) = (z[parent].Magnitude, (z[parent] + step).Magnitude);
            (z[node], km[node]) = (z[parent] + step, km[parent] + b.LengthKm);
            deepest = Math.Max(deepest, far);
            if (b.Coupler || far < low || near > high) continue;
            var exact = near <= target && target <= far;
            var f = Fraction(z[parent], step, Math.Clamp(target, near, far));
            var from = parent;
            var to = b.From == from ? b.To : b.From;
            spots.Add(new(b.Index, b.Id, model.Buses[from].Id, model.Buses[to].Id, b.LengthKm, f * b.LengthKm, km[parent] + f * b.LengthKm,
                Amps(near), Amps(far), exact, zone.Contains(node)));
        }
        var ordered = spots.OrderByDescending(s => s.InZone).ThenByDescending(s => s.Exact)
            .ThenBy(s => Math.Abs(Math.Log(Math.Clamp(measuredA, s.FarA, s.NearA) / measuredA))).ThenBy(s => s.DistanceKm).Take(MostSpots).ToList();
        return new(model.Feeders[feeder].Id, measuredA, type, target, Amps(sources[substation].Magnitude), Amps(deepest), ordered);
    }

    /// <summary>The part of the section from its start where the impedance from the source reaches <paramref name="target"/>.</summary>
    private static double Fraction(Complex start, Complex step, double target)
    {
        // |start + f·step|² = target², a quadratic in f that grows on [0, 1].
        var a = step.Magnitude * step.Magnitude;
        var b = 2 * (start.Real * step.Real + start.Imaginary * step.Imaginary);
        var c = start.Magnitude * start.Magnitude - target * target;
        if (a <= 0) return 0;
        var d = Math.Max(0, b * b - 4 * a * c);
        return Math.Clamp((-b + Math.Sqrt(d)) / (2 * a), 0, 1);
    }

    /// <summary>Everything in front of the medium-voltage busbars in the normal state of the 110 and 35 kV network.</summary>
    public static Complex[] Sources(GridModel model) => ProtectionStudy.Sources(model, model.Supply?.NormalState());

    /// <summary>What the protection would measure for a fault in the middle of a section, for a simulation.</summary>
    public static double? Current(GridModel model, Topology topology, Complex[] sources, int branch, FaultType type)
    {
        var node = model.BranchNode(branch);
        if (topology.NodeSubstation[node] is not (>= 0 and var substation)) return null;
        var path = topology.PathToSource(model, node).Select(sw => model.Switches[sw].Branch).Where(b => b != branch).Distinct();
        var z = sources[substation] + path.Select(b => model.Branches[b]).Aggregate(Complex.Zero, (s, b) => s + new Complex(b.Cable.ROhmPerKm * b.LengthKm, b.Cable.XOhmPerKm * b.LengthKm));
        var own = model.Branches[branch];
        z += new Complex(own.Cable.ROhmPerKm * own.LengthKm, own.Cable.XOhmPerKm * own.LengthKm) / 2;
        var volts = model.Kv(model.Substations[substation].Bus) * 1000;
        return volts / ((type == FaultType.ThreePhase ? Math.Sqrt(3) : 2) * z.Magnitude);
    }
}
