namespace SmartGrid.Core;

/// <summary>What a solar plant is asked to do for the voltage.</summary>
/// <param name="Kvar">Reactive power: positive when it takes it from the network (lowers the voltage), negative when it gives it.</param>
/// <param name="Percent">Limit of the active power in percent of what it delivers now; 100 when it is not limited.</param>
public sealed record PlantVoltageStep(string Plant, string Name, double Kw, double Kvar, double Percent);

/// <summary>A capacitor bank to switch on or off for the voltage.</summary>
public sealed record CapacitorStep(int Capacitor, string Id, string Station, double Kvar, bool On);

/// <summary>Voltages of the part of the network one substation supplies, now and with the advised regulation.</summary>
/// <param name="Target">Voltage the regulator holds on the busbar, in per unit; null when nobody knows it (work with equipment).</param>
/// <param name="AdvisedTarget">Busbar voltage with the advised position, rounded so it can be set on a regulator.</param>
/// <param name="Solved">Everything stays between <see cref="VoltageStudy.Low"/> and <see cref="VoltageStudy.High"/> with the advice.</param>
public sealed record SubstationVoltage(int Substation, string Name, int Tap, bool Manual, double? Target,
    VoltageSpread Now, int AdvisedTap, double AdvisedTarget, VoltageSpread Advised, IReadOnlyList<PlantVoltageStep> Plants, bool Solved, string Advice)
{
    public bool Within => Now.Within;
    public bool Changes => AdvisedTap != Tap || Plants.Count > 0 || Capacitors.Count > 0;
    /// <summary>Banks to switch, before anything is asked of the plants.</summary>
    public IReadOnlyList<CapacitorStep> Capacitors { get; init; } = [];
}

/// <summary>The lowest and the highest voltage of the stations one substation supplies.</summary>
public sealed record VoltageSpread(double Busbar, double Min, string MinAt, double Max, string MaxAt, bool Converged)
{
    public bool Within => Converged && Min >= VoltageStudy.Low - 1e-9 && Max <= VoltageStudy.High + 1e-9;
    /// <summary>How far outside the band, summed over both ends; zero when it is within.</summary>
    public double Excess => !Converged ? double.PositiveInfinity : Math.Max(0, VoltageStudy.Low - Min) + Math.Max(0, Max - VoltageStudy.High);
    /// <summary>The smaller distance to either end of the band.</summary>
    public double Margin => Math.Min(Min - VoltageStudy.Low, VoltageStudy.High - Max);
}

/// <summary>
/// Advice for the voltage in the present state: the position of each regulator, then capacitor banks that can be
/// switched, then the reactive power of the solar plants, and only then a limit of their active power. Fixed banks and
/// line regulators are part of every calculation. The band is an assumption of the planning practice; the rules of the
/// utility decide.
/// </summary>
public static class VoltageStudy
{
    public const double Low = 0.95, High = 1.05;
    /// <summary>Power factor a plant inverter can hold, both ways. An assumption, the connection agreement decides.</summary>
    public const double PlantPowerFactor = 0.95;
    private const int LimitStep = 10;

    /// <param name="pv">Solar production per bus now, in kW.</param>
    public static IReadOnlyList<SubstationVoltage> Create(GridModel model, Topology topology, BusLoads loads, int[] taps, bool[] manual, double[]? targets, double[] pv)
    {
        var result = new List<SubstationVoltage>();
        foreach (var s in model.Substations)
        {
            if (topology.Loops.Contains(s.Index) || topology.NodeSubstation[s.Bus] != s.Index) continue;
            int[] buses = [.. model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && topology.NodeSubstation[b.Index] == s.Index).Select(b => b.Index)];
            if (buses.Length == 0) continue;
            result.Add(Study(model, topology, loads, taps, manual, targets, pv, s, buses));
        }
        return result;
    }

    private static SubstationVoltage Study(GridModel model, Topology topology, BusLoads loads, int[] taps, bool[] manual, double[]? targets, double[] pv, Substation s, int[] buses)
    {
        var now = Spread(model, topology, loads, taps, s, buses, taps[s.Index]);
        // What is within the band stays as it is; a regulator is not moved only to be nearer the middle.
        var (tap, best) = now.Within ? (taps[s.Index], now) : BestTap(model, topology, loads, taps, s, buses);
        // Banks belong to the utility and cost nothing to switch: the larger first, while each one helps.
        var banks = new List<CapacitorStep>();
        if (!best.Within && best.Converged)
        {
            var raise = best.Min < Low;
            var off = loads.CapacitorsOff ?? new bool[model.Capacitors.Count];
            foreach (var c in model.Capacitors.Where(c => c.Switched && topology.IsLive(c.Bus) && topology.NodeSubstation[c.Bus] == s.Index && off[c.Index] == raise)
                         .OrderByDescending(c => c.Kvar))
            {
                var next = (bool[])off.Clone();
                next[c.Index] = !raise;
                var switched = loads with { CapacitorsOff = next };
                var (t, spread) = BestTap(model, topology, switched, taps, s, buses);
                if (spread.Excess >= best.Excess - 1e-6) continue;
                (tap, best, loads, off) = (t, spread, switched, next);
                banks.Add(new(c.Index, c.Id, model.Buses[c.Bus].Id, c.Kvar, raise));
                if (best.Within) break;
            }
        }
        var plants = PlantsOf(model, topology, pv, s.Index);
        var steps = new List<PlantVoltageStep>();
        var tan = Math.Tan(Math.Acos(PlantPowerFactor));

        if (!best.Within && plants.Count > 0 && (best.Max > High || best.Min < Low))
        {
            // Reactive power first: it costs the owner nothing. Taking it lowers the voltage, giving it raises it.
            var sign = best.Max > High ? 1 : -1;
            var reactive = With(loads, plants, p => (0, sign * p.Kw * tan));
            var (t, spread) = BestTap(model, topology, reactive, taps, s, buses);
            if (spread.Excess < best.Excess - 1e-6)
            {
                (tap, best) = (t, spread);
                steps = [.. plants.Select(p => new PlantVoltageStep(p.Plant.Id, p.Plant.Name, p.Kw, sign * p.Kw * tan, 100))];
                // Then less production, only for too high a voltage.
                for (var percent = 100 - LimitStep; percent >= 0 && !best.Within && sign > 0; percent -= LimitStep)
                {
                    var limited = With(loads, plants, p => (p.Kw * (100 - percent) / 100.0, p.Kw * percent / 100.0 * tan));
                    (t, spread) = BestTap(model, topology, limited, taps, s, buses);
                    if (spread.Excess >= best.Excess - 1e-6) continue;
                    (tap, best) = (t, spread);
                    steps = [.. plants.Select(p => new PlantVoltageStep(p.Plant.Id, p.Plant.Name, p.Kw * percent / 100.0, p.Kw * percent / 100.0 * tan, percent))];
                }
            }
        }

        var target = Math.Round(best.Busbar * 200) / 200;
        return new(s.Index, s.Name, taps[s.Index], manual[s.Index], targets?[s.Index] ?? (manual[s.Index] ? null : VoltageRegulator.TargetPu),
            now, tap, target, best, steps, best.Within, Advice(now, taps[s.Index], tap, target, best, steps, banks)) { Capacitors = banks };
    }

    private static string Advice(VoltageSpread now, int tap, int advised, double target, VoltageSpread best, IReadOnlyList<PlantVoltageStep> plants, IReadOnlyList<CapacitorStep> banks)
    {
        if (now.Within && advised == tap) return L("Napon je u granicama, ništa ne treba menjati.");
        var parts = new List<string>();
        if (advised != tap) parts.Add(L($"regulator u položaj {advised:+0;-0;0} (cilj na sabirnicama {target:0.000})"));
        foreach (var b in banks) parts.Add(L($"{(b.On ? L("uključiti") : L("isključiti"))} kondenzatorsku bateriju {b.Id} u {b.Station}"));
        if (plants.Count > 0)
            parts.Add(plants.All(p => p.Percent == 100)
                ? L($"elektrane {(plants[0].Kvar > 0 ? L("da uzimaju") : L("da daju"))} reaktivnu snagu (cos φ {PlantPowerFactor:0.00})")
                : L($"elektrane ograničiti na {plants[0].Percent}% sadašnje proizvodnje i da uzimaju reaktivnu snagu"));
        var text = parts.Count == 0 ? L("Bolje se ne može samo regulatorom") : L($"Predlog: {string.Join(", pa ", parts)}");
        return best.Within ? text + "." : L($"{text}. Ni tako napon nije u granicama ({best.Min:0.000}–{best.Max:0.000}): treba pojačati mrežu ili prebaciti deo potrošača.");
    }

    private sealed record Source(PowerPlant Plant, double Kw);

    private static List<Source> PlantsOf(GridModel model, Topology topology, double[] pv, int substation) =>
    [
        .. model.Plants.Where(p => topology.IsLive(p.Bus) && topology.NodeSubstation[p.Bus] == substation)
            .Select(p => new Source(p, Math.Min(p.Kw, pv[p.Bus] * p.Kw / Math.Max(1e-9, model.PlantsAt(p.Bus).Sum(x => x.Kw)))))
            .Where(p => p.Kw > 0.5),
    ];

    /// <param name="change">Extra load at the plant: active power it no longer gives, reactive power it takes.</param>
    private static BusLoads With(BusLoads loads, IEnumerable<Source> plants, Func<Source, (double Kw, double Kvar)> change)
    {
        var (kw, kvar) = ((double[])loads.Kw.Clone(), (double[])loads.Kvar.Clone());
        foreach (var p in plants)
        {
            var (dp, dq) = change(p);
            kw[p.Plant.Bus] += dp;
            kvar[p.Plant.Bus] += dq;
        }
        return new BusLoads(kw, kvar) { SupplyPu = loads.SupplyPu, CapacitorsOff = loads.CapacitorsOff };
    }

    /// <summary>The position with the least excess, and of those the one farthest from both ends of the band.</summary>
    private static (int Tap, VoltageSpread Spread) BestTap(GridModel model, Topology topology, BusLoads loads, int[] taps, Substation s, int[] buses)
    {
        (int Tap, VoltageSpread Spread)? best = null;
        for (var t = -PowerFlow.MaxTap; t <= PowerFlow.MaxTap; t++)
        {
            var spread = Spread(model, topology, loads, taps, s, buses, t);
            if (best is null || spread.Excess < best.Value.Spread.Excess - 1e-9
                || Math.Abs(spread.Excess - best.Value.Spread.Excess) <= 1e-9 && (spread.Margin > best.Value.Spread.Margin + 1e-9
                    || Math.Abs(spread.Margin - best.Value.Spread.Margin) <= 1e-9 && Math.Abs(t - taps[s.Index]) < Math.Abs(best.Value.Tap - taps[s.Index])))
                best = (t, spread);
        }
        return best!.Value;
    }

    private static VoltageSpread Spread(GridModel model, Topology topology, BusLoads loads, int[] taps, Substation s, int[] buses, int tap)
    {
        var work = (int[])taps.Clone();
        work[s.Index] = tap;
        var flow = PowerFlow.Solve(model, topology, loads, work, s.Index, allowLoops: !topology.IsRadial);
        if (!flow.SubstationConverged[s.Index]) return new(double.NaN, double.NaN, "", double.NaN, "", false);
        var live = buses.Where(b => !double.IsNaN(flow.VoltagePu[b])).ToList();
        if (live.Count == 0) return new(flow.VoltagePu[s.Bus], double.NaN, "", double.NaN, "", false);
        var (low, high) = (live.MinBy(b => flow.VoltagePu[b]), live.MaxBy(b => flow.VoltagePu[b]));
        return new(flow.VoltagePu[s.Bus], flow.VoltagePu[low], model.Buses[low].Id, flow.VoltagePu[high], model.Buses[high].Id, true);
    }
}
