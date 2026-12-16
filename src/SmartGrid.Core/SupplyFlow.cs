using System.Numerics;

namespace SmartGrid.Core;

public sealed class SupplyFlowResult
{
    public required bool Converged { get; init; }
    /// <summary>Per busbar, NaN without supply.</summary>
    public required double[] VoltagePu { get; init; }
    public required double[] AngleDeg { get; init; }
    /// <summary>Per element, at the From end. For a substation it is the current on the 110 or 35 kV side.</summary>
    public required double[] CurrentA { get; init; }
    /// <summary>Per element: current of a line or coupler against its limit, apparent power of a transformer against its rating.</summary>
    public required double[] LoadingPercent { get; init; }
    /// <summary>Per element, at the From end, positive from From to To.</summary>
    public required double[] FlowKw { get; init; }
    public required double[] FlowKvar { get; init; }
    public required double[] InfeedKw { get; init; }
    public required double[] InfeedKvar { get; init; }
    /// <summary>Per element. Only transformers with a regulator move.</summary>
    public required int[] Taps { get; init; }
    /// <summary>Per medium-voltage substation.</summary>
    public required bool[] Available { get; init; }
    /// <summary>Per medium-voltage substation: voltage of the busbar that supplies it. One for an ideal source, zero without supply.</summary>
    public required double[] SupplyPu { get; init; }
    public required SupplyTopology Topology { get; init; }
    public double LossesKw { get; init; }
}

/// <summary>
/// Power flow of the supply network, which may contain loops. Every element is a pi equivalent in per unit; the
/// voltages follow from a fixed-point iteration on the factorised admittance matrix, with constant-power loads.
/// The networks above one area have a few hundred busbars, so this takes milliseconds.
/// </summary>
public sealed class SupplySolver(GridModel model)
{
    public const double BaseMva = 100;
    private const double StrongSourceMva = 20_000;
    /// <summary>A coupler or a line without impedance would make the matrix singular.</summary>
    private const double MinImpedancePu = 1e-4;
    private const int MaxIterations = 80;
    private const double Tolerance = 1e-9;

    private readonly SupplyNetwork _net = model.Supply ?? throw new ArgumentException("The model has no supply network.");
    private bool[]? _closed;
    private int[]? _taps;
    private Factorised? _system;

    /// <param name="substationKw">Demand of every medium-voltage substation on its supply side.</param>
    /// <param name="regulate">Lets the automatic regulators settle; otherwise the taps stay as given.</param>
    public SupplyFlowResult Solve(bool[] closed, int[] taps, double[] substationKw, double[] substationKvar, bool regulate = true, bool[]? manual = null)
    {
        var work = (int[])taps.Clone();
        var result = SolveOnce(closed, work, substationKw, substationKvar);
        for (var i = 0; regulate && i < 40 && result.Converged && Regulate(result, work, manual); i++)
            result = SolveOnce(closed, work, substationKw, substationKvar);
        return result;
    }

    private bool Regulate(SupplyFlowResult flow, int[] taps, bool[]? manual)
    {
        var moved = false;
        foreach (var e in _net.Elements)
        {
            if (e.Kind != SupplyKind.Transformer || e.TargetPu <= 0 || manual?[e.Index] == true || !flow.Topology.Carries[e.Index]) continue;
            var deadband = Math.Max(VoltageRegulator.DeadbandPu, 0.6 * e.TapStepPercent / 100);
            var error = flow.VoltagePu[e.To] - e.TargetPu;
            if (error < -deadband && taps[e.Index] < e.MaxTap) { taps[e.Index]++; moved = true; }
            else if (error > deadband && taps[e.Index] > e.MinTap) { taps[e.Index]--; moved = true; }
        }
        return moved;
    }

    private SupplyFlowResult SolveOnce(bool[] closed, int[] taps, double[] substationKw, double[] substationKvar)
    {
        if (_system is null || !closed.AsSpan().SequenceEqual(_closed) || !taps.AsSpan().SequenceEqual(_taps))
        {
            _system = Factorise(closed, taps);
            (_closed, _taps) = ((bool[])closed.Clone(), (int[])taps.Clone());
        }
        var system = _system;
        var (n, map) = (system.Count, system.Map);

        var load = new Complex[n];
        var available = system.Topology.Available(model);
        var supply = new double[model.Substations.Count];
        foreach (var s in model.Substations)
        {
            var e = _net.ElementOf(s.Index);
            if (e < 0) { supply[s.Index] = 1; continue; }
            if (available[s.Index]) load[map[_net.Elements[e].From]] += new Complex(substationKw[s.Index], substationKvar[s.Index]) / 1000 / BaseMva;
        }

        var v = new Complex[n];
        Array.Fill(v, Complex.One);
        var converged = n == 0;
        for (var iteration = 0; iteration < MaxIterations && !converged; iteration++)
        {
            var current = (Complex[])system.Injection.Clone();
            for (var k = 0; k < n; k++) if (load[k] != Complex.Zero) current[k] -= Complex.Conjugate(load[k] / v[k]);
            var next = system.Lu.Solve(current);
            var worst = 0.0;
            for (var k = 0; k < n; k++) worst = Math.Max(worst, (next[k] - v[k]).Magnitude);
            v = next;
            if (double.IsNaN(worst) || worst > 10) break;
            converged = worst < Tolerance;
        }

        var buses = _net.Buses.Count;
        var (pu, angle) = (new double[buses], new double[buses]);
        Array.Fill(pu, double.NaN);
        Complex V(int bus) => map[bus] >= 0 ? v[map[bus]] : Complex.Zero;
        for (var b = 0; b < buses; b++)
            if (map[b] >= 0) (pu[b], angle[b]) = (v[map[b]].Magnitude, v[map[b]].Phase * 180 / Math.PI);
        foreach (var s in model.Substations)
            if (_net.ElementOf(s.Index) is var e && e >= 0 && available[s.Index]) supply[s.Index] = pu[_net.Elements[e].From];

        var count = _net.Elements.Count;
        var (amps, loading, kw, kvar) = (new double[count], new double[count], new double[count], new double[count]);
        foreach (var e in _net.Elements)
        {
            if (!system.Topology.Carries[e.Index]) continue;
            var from = V(e.From);
            var flow = e.Kind == SupplyKind.Substation
                ? new Complex(substationKw[e.To], substationKvar[e.To]) / 1000 / BaseMva
                : from * Complex.Conjugate(Branch(e, taps).FromCurrent(from, V(e.To)));
            var current = from.Magnitude > 0 ? flow.Magnitude / from.Magnitude * BaseCurrent(_net.Buses[e.From].Kv) : 0;
            (amps[e.Index], kw[e.Index], kvar[e.Index]) = (current, flow.Real * BaseMva * 1000, flow.Imaginary * BaseMva * 1000);
            loading[e.Index] = e.Kind switch
            {
                SupplyKind.Transformer => flow.Magnitude * BaseMva / e.RatedMva * 100,
                SupplyKind.Substation => flow.Magnitude * BaseMva / model.Substations[e.To].RatedMva * 100,
                _ => e.RatedA > 0 ? current / e.RatedA * 100 : 0,
            };
        }

        var (infeedKw, infeedKvar) = (new double[_net.Infeeds.Count], new double[_net.Infeeds.Count]);
        foreach (var i in _net.Infeeds)
        {
            if (map[i.Bus] < 0) continue;
            var at = V(i.Bus);
            var power = at * Complex.Conjugate(Source(i) * (i.VoltagePu - at)) * BaseMva * 1000;
            (infeedKw[i.Index], infeedKvar[i.Index]) = (power.Real, power.Imaginary);
        }
        var demand = model.Substations.Where(s => available[s.Index] && _net.ElementOf(s.Index) >= 0).Sum(s => substationKw[s.Index]);

        return new SupplyFlowResult
        {
            Converged = converged, VoltagePu = pu, AngleDeg = angle, CurrentA = amps, LoadingPercent = loading, FlowKw = kw, FlowKvar = kvar,
            InfeedKw = infeedKw, InfeedKvar = infeedKvar, Taps = (int[])taps.Clone(), Available = available, SupplyPu = supply,
            Topology = system.Topology, LossesKw = converged ? infeedKw.Sum() - demand : 0,
        };
    }

    /// <summary>
    /// Per medium-voltage substation, what a short circuit on the busbar that supplies it sees of this network, in per
    /// unit. Null for a substation that is not connected to it.
    /// </summary>
    public Complex?[] Impedances(bool[] closed)
    {
        var system = Factorise(closed, new int[_net.Elements.Count]);
        var known = new Dictionary<int, Complex>();
        return [.. model.Substations.Select(s =>
        {
            if (_net.ElementOf(s.Index) is not (>= 0 and var e) || !system.Topology.Carries[e]) return (Complex?)null;
            var k = system.Map[_net.Elements[e].From];
            if (known.TryGetValue(k, out var z)) return z;
            var unit = new Complex[system.Count];
            unit[k] = Complex.One;
            return known[k] = system.Lu.Solve(unit)[k];
        })];
    }

    private sealed record Factorised(SupplyTopology Topology, int[] Map, int Count, SparseLu Lu, Complex[] Injection);

    private Factorised Factorise(bool[] closed, int[] taps)
    {
        var topology = SupplyTopology.Trace(_net, closed);
        var map = new int[_net.Buses.Count];
        var n = 0;
        for (var b = 0; b < map.Length; b++) map[b] = topology.Live[b] ? n++ : -1;

        var rows = Enumerable.Range(0, n).Select(_ => new Dictionary<int, Complex>()).ToArray();
        void Add(int i, int j, Complex value) => rows[i][j] = rows[i].GetValueOrDefault(j) + value;
        foreach (var e in _net.Elements)
        {
            if (e.Kind == SupplyKind.Substation || !topology.Carries[e.Index]) continue;
            var (f, t) = (map[e.From], map[e.To]);
            var b = Branch(e, taps);
            Add(f, f, b.Yff);
            Add(f, t, b.Yft);
            Add(t, f, b.Yft);
            Add(t, t, b.Ytt);
        }
        var injection = new Complex[n];
        foreach (var i in _net.Infeeds)
        {
            if (map[i.Bus] is not (>= 0 and var k)) continue;
            var y = Source(i);
            Add(k, k, y);
            injection[k] += y * i.VoltagePu;
        }
        return new Factorised(topology, map, n, SparseLu.Factor(rows), injection);
    }

    private static Complex Source(Infeed i) => 1 / new Complex(0, BaseMva / (i.ShortCircuitMva > 0 ? i.ShortCircuitMva : StrongSourceMva));

    /// <summary>Admittances of an element: an ideal transformer with ratio n on the From side, then the series impedance.</summary>
    private readonly record struct Pi(Complex Yff, Complex Yft, Complex Ytt)
    {
        public Complex FromCurrent(Complex from, Complex to) => Yff * from + Yft * to;
    }

    private Pi Branch(SupplyElement e, int[] taps)
    {
        var kv = _net.Buses[e.From].Kv;
        Complex z;
        var (ratio, shunt) = (1.0, Complex.Zero);
        switch (e.Kind)
        {
            case SupplyKind.Transformer:
                z = new Complex(0, e.UkPercent / 100 * BaseMva / e.RatedMva);
                ratio = 1 + taps[e.Index] * e.TapStepPercent / 100;
                break;
            case SupplyKind.Line:
                var zBase = kv * kv / BaseMva;
                z = new Complex(e.ROhm, e.XOhm) / zBase;
                shunt = new Complex(0, e.BMicroS * 1e-6 * zBase / 2);
                break;
            default:
                z = Complex.Zero;
                break;
        }
        if (z.Magnitude < MinImpedancePu) z = new Complex(0, MinImpedancePu);
        var y = 1 / z;
        return new Pi(ratio * ratio * y + shunt, -ratio * y, y + shunt);
    }

    private static double BaseCurrent(double kv) => BaseMva * 1000 / (Math.Sqrt(3) * kv);
}

public static class SupplyFlow
{
    /// <summary>Demand of every medium-voltage substation on its supply side: the busbar power plus the reactive loss of its transformer.</summary>
    public static (double[] Kw, double[] Kvar) Demand(GridModel model, PowerFlowResult flow)
    {
        var (kw, kvar) = (new double[model.Substations.Count], new double[model.Substations.Count]);
        foreach (var s in model.Substations)
        {
            var mva = Math.Sqrt(Math.Pow(flow.SubstationKw[s.Index], 2) + Math.Pow(flow.SubstationKvar[s.Index], 2)) / 1000;
            kw[s.Index] = flow.SubstationKw[s.Index];
            kvar[s.Index] = flow.SubstationKvar[s.Index] + mva * mva / s.RatedMva * s.ShortCircuitPercent / 100 * 1000;
        }
        return (kw, kvar);
    }

    /// <summary>
    /// Solves both networks until they agree: the supply voltages set the substations' voltages, and the substations'
    /// demand loads the supply network. Used where there is time for it, such as the check of an imported file.
    /// </summary>
    public static (Topology Topology, PowerFlowResult Flow, SupplyFlowResult Supply) SolveBoth(GridModel model, bool[] closed, bool[] supplyClosed,
        BusLoads loads, int[] taps, int[] supplyTaps, int? onlySubstation = null)
    {
        var solver = new SupplySolver(model);
        var available = SupplyTopology.Trace(model.Supply!, supplyClosed).Available(model);
        var sources = Enumerable.Range(0, available.Length).Where(s => available[s] && (onlySubstation is null || onlySubstation == s)).ToList();
        var topology = Topology.Trace(model, closed, sources);
        var supplyPu = Enumerable.Repeat(1.0, model.Substations.Count).ToArray();
        PowerFlowResult flow = null!;
        SupplyFlowResult supply = null!;
        for (var i = 0; i < 6; i++)
        {
            flow = VoltageRegulator.SolveSettled(model, topology, loads with { SupplyPu = supplyPu }, taps, onlySubstation: onlySubstation);
            var (kw, kvar) = Demand(model, flow);
            supply = solver.Solve(supplyClosed, supplyTaps, kw, kvar);
            var change = supply.SupplyPu.Zip(supplyPu, (a, b) => Math.Abs(a - b)).DefaultIfEmpty(0).Max();
            supplyPu = supply.SupplyPu;
            if (change < 1e-5 || !supply.Converged) break;
        }
        return (topology, flow, supply);
    }
}

/// <summary>
/// LU factorisation of a sparse matrix with a symmetric pattern, in minimum-degree order. Admittance matrices are
/// diagonally dominant, so no pivoting for size is needed.
/// </summary>
public sealed class SparseLu
{
    private readonly int[] _order;
    private readonly (int Row, Complex Factor)[][] _lower;
    private readonly Dictionary<int, Complex>[] _upper;

    private SparseLu(int[] order, (int, Complex)[][] lower, Dictionary<int, Complex>[] upper) => (_order, _lower, _upper) = (order, lower, upper);

    public static SparseLu Factor(Dictionary<int, Complex>[] matrix)
    {
        var n = matrix.Length;
        var rows = matrix.Select(r => new Dictionary<int, Complex>(r)).ToArray();
        var neighbours = rows.Select((r, i) => r.Keys.Where(j => j != i).ToHashSet()).ToArray();
        var active = Enumerable.Repeat(true, n).ToArray();
        var (order, lower, upper) = (new int[n], new (int, Complex)[n][], new Dictionary<int, Complex>[n]);
        for (var step = 0; step < n; step++)
        {
            var pivot = -1;
            for (var i = 0; i < n; i++)
                if (active[i] && (pivot < 0 || neighbours[i].Count < neighbours[pivot].Count)) pivot = i;
            active[pivot] = false;
            order[step] = pivot;
            var row = rows[pivot];
            var diagonal = row.GetValueOrDefault(pivot);
            if (diagonal == Complex.Zero) throw new InvalidOperationException("The admittance matrix is singular.");
            var factors = new List<(int, Complex)>();
            foreach (var i in neighbours[pivot])
            {
                if (!active[i] || !rows[i].Remove(pivot, out var value)) continue;
                var factor = value / diagonal;
                factors.Add((i, factor));
                foreach (var (j, u) in row)
                {
                    if (j == pivot) continue;
                    rows[i][j] = rows[i].GetValueOrDefault(j) - factor * u;
                    if (j != i) { neighbours[i].Add(j); neighbours[j].Add(i); }
                }
                neighbours[i].Remove(pivot);
            }
            lower[step] = [.. factors];
            upper[pivot] = row;
        }
        return new SparseLu(order, lower, upper);
    }

    public Complex[] Solve(Complex[] right)
    {
        var x = (Complex[])right.Clone();
        for (var step = 0; step < _order.Length; step++)
        {
            var p = _order[step];
            foreach (var (i, factor) in _lower[step]) x[i] -= factor * x[p];
        }
        for (var step = _order.Length - 1; step >= 0; step--)
        {
            var p = _order[step];
            var sum = x[p];
            foreach (var (j, u) in _upper[p]) if (j != p) sum -= u * x[j];
            x[p] = sum / _upper[p][p];
        }
        return x;
    }
}
