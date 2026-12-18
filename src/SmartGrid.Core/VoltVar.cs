namespace SmartGrid.Core;

/// <summary>What the voltage and the capacitor banks are set for.</summary>
public enum VoltVarGoal
{
    /// <summary>The least losses in the lines and cables.</summary>
    Losses,
    /// <summary>The lowest voltage the band allows, so the customers take less (conservation voltage reduction), plus the losses.</summary>
    Demand,
}

/// <summary>What the optimization advises for the part of the network one substation supplies.</summary>
/// <param name="Target">Busbar voltage to hold, in per unit, rounded so it can be set on a regulator.</param>
/// <param name="DemandSavingKw">Estimate of how much less the customers take, from <see cref="VoltVarOptimization.CvrFactor"/>.</param>
/// <param name="Feasible">The voltage of every station can stay inside the band with its margin.</param>
public sealed record VoltVarStep(int Substation, string Name, bool Manual, int TapNow, int Tap, double BusbarNow, double Target,
    IReadOnlyList<CapacitorStep> Capacitors, VoltageSpread Now, VoltageSpread After, double LossesNowKw, double LossesKw,
    double DemandSavingKw, bool Feasible)
{
    public bool Changes => Tap != TapNow || Capacitors.Count > 0;
    public double LossSavingKw => LossesNowKw - LossesKw;
    public double SavingKw => LossSavingKw + DemandSavingKw;
}

public sealed record VoltVarPlan(VoltVarGoal Goal, DateTime At, IReadOnlyList<VoltVarStep> Substations)
{
    public IEnumerable<VoltVarStep> Changes => Substations.Where(s => s.Changes);
    public double LossSavingKw => Changes.Sum(s => s.LossSavingKw);
    public double DemandSavingKw => Changes.Sum(s => s.DemandSavingKw);
    public double SavingKw => LossSavingKw + DemandSavingKw;
}

/// <summary>
/// Volt/VAR optimization: the busbar voltage of each substation together with its switched capacitor banks. Every
/// station must stay inside the voltage band with a margin; inside it the busbar voltage and the banks are chosen for
/// the least losses, or also for the lowest voltage, at which the customers take less. Line regulators hold their own
/// voltage and are part of every calculation. The loads are taken as they are now; how much less they take at a lower
/// voltage is an estimate from the CVR factor, which differs from network to network and should be measured.
/// </summary>
public static class VoltVarOptimization
{
    /// <summary>Percent less active power per percent lower voltage. An assumption; measured values are 0.5–1.0.</summary>
    public const double CvrFactor = 0.8;
    /// <summary>Distance kept from both ends of the band, for the load that changes until the next run.</summary>
    public const double Margin = 0.01;
    /// <summary>A change that saves less is not worth a switching operation.</summary>
    public const double MinSavingKw = 0.5;

    public static double Low => VoltageStudy.Low + Margin;
    public static double High => VoltageStudy.High - Margin;

    public static VoltVarPlan Optimize(GridModel model, Topology topology, BusLoads loads, int[] taps, bool[] manual, VoltVarGoal goal, DateTime at,
        double cvrFactor = CvrFactor)
    {
        var result = new List<VoltVarStep>();
        foreach (var s in model.Substations)
        {
            if (topology.Loops.Contains(s.Index) || topology.NodeSubstation[s.Bus] != s.Index) continue;
            int[] buses = [.. model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && topology.NodeSubstation[b.Index] == s.Index).Select(b => b.Index)];
            if (buses.Length == 0) continue;
            result.Add(Optimize(model, topology, loads, taps, manual[s.Index], goal, cvrFactor, s, buses));
        }
        return new(goal, at, result);
    }

    private sealed record Point(int Tap, VoltageSpread Spread, double LossesKw, double Demand, bool Feasible)
    {
        public double Cost(VoltVarGoal goal) => LossesKw + (goal == VoltVarGoal.Demand ? Demand : 0);
    }

    private static VoltVarStep Optimize(GridModel model, Topology topology, BusLoads loads, int[] taps, bool manual, VoltVarGoal goal, double cvr,
        Substation s, int[] buses)
    {
        var off = loads.CapacitorsOff ?? new bool[model.Capacitors.Count];
        var now = Evaluate(model, topology, loads, taps, s, buses, taps[s.Index], cvr);
        var best = BestTap(model, topology, loads, taps, s, buses, goal, cvr, now);
        var banks = model.Capacitors.Where(c => c.Switched && topology.IsLive(c.Bus) && topology.NodeSubstation[c.Bus] == s.Index).ToList();
        var chosen = (bool[])off.Clone();

        // One bank at a time, the one that helps most, while one still helps by more than a switching is worth.
        for (var round = 0; round < banks.Count; round++)
        {
            (Point Point, bool[] Off)? step = null;
            foreach (var c in banks)
            {
                var next = (bool[])chosen.Clone();
                next[c.Index] = !next[c.Index];
                var point = BestTap(model, topology, loads with { CapacitorsOff = next }, taps, s, buses, goal, cvr, now);
                if (Better(point, step?.Point ?? best, goal)) step = (point, next);
            }
            if (step is not { } found) break;
            (best, chosen) = found;
        }

        // Nothing is moved for less than a switching is worth, unless the voltage is outside the band now.
        if (now.Feasible && now.Cost(goal) - best.Cost(goal) < MinSavingKw) (best, chosen) = (now, (bool[])off.Clone());
        List<CapacitorStep> steps =
        [
            .. banks.Where(c => chosen[c.Index] != off[c.Index])
                .Select(c => new CapacitorStep(c.Index, c.Id, model.Buses[c.Bus].Id, c.Kvar, !chosen[c.Index])),
        ];
        var demandSaving = (now.Demand - best.Demand);
        return new(s.Index, s.Name, manual, taps[s.Index], best.Tap, now.Spread.Busbar, Math.Round(best.Spread.Busbar * 200) / 200, steps,
            now.Spread, best.Spread, now.LossesKw, best.LossesKw, demandSaving, best.Feasible);
    }

    /// <summary>A feasible point beats any that is not; of two that are not, the one nearer the band.</summary>
    private static bool Better(Point a, Point b, VoltVarGoal goal) =>
        a.Feasible && !b.Feasible || a.Feasible == b.Feasible && (a.Feasible
            ? a.Cost(goal) < b.Cost(goal) - MinSavingKw
            : a.Spread.Excess < b.Spread.Excess - 1e-6);

    private static Point BestTap(GridModel model, Topology topology, BusLoads loads, int[] taps, Substation s, int[] buses, VoltVarGoal goal, double cvr, Point now)
    {
        Point? best = null;
        for (var t = -PowerFlow.MaxTap; t <= PowerFlow.MaxTap; t++)
        {
            var point = Evaluate(model, topology, loads, taps, s, buses, t, cvr);
            if (best is null || point.Feasible && !best.Feasible
                || point.Feasible == best.Feasible && (point.Feasible
                    ? point.Cost(goal) < best.Cost(goal) - 1e-6 || Math.Abs(point.Cost(goal) - best.Cost(goal)) <= 1e-6 && Math.Abs(t - now.Tap) < Math.Abs(best.Tap - now.Tap)
                    : point.Spread.Excess < best.Spread.Excess - 1e-9))
                best = point;
        }
        return best!;
    }

    private static Point Evaluate(GridModel model, Topology topology, BusLoads loads, int[] taps, Substation s, int[] buses, int tap, double cvr)
    {
        var work = (int[])taps.Clone();
        work[s.Index] = tap;
        var flow = PowerFlow.Solve(model, topology, loads, work, s.Index, allowLoops: !topology.IsRadial);
        if (!flow.SubstationConverged[s.Index]) return new(tap, new(double.NaN, double.NaN, "", double.NaN, "", false), double.PositiveInfinity, 0, false);
        var live = buses.Where(b => !double.IsNaN(flow.VoltagePu[b])).ToList();
        if (live.Count == 0) return new(tap, new(flow.VoltagePu[s.Bus], double.NaN, "", double.NaN, "", false), double.PositiveInfinity, 0, false);
        var (low, high) = (live.MinBy(b => flow.VoltagePu[b]), live.MaxBy(b => flow.VoltagePu[b]));
        var spread = new VoltageSpread(flow.VoltagePu[s.Bus], flow.VoltagePu[low], model.Buses[low].Id, flow.VoltagePu[high], model.Buses[high].Id, true);
        // What the customers take above what they would take at the rated voltage, by the CVR factor.
        var demand = live.Sum(b => Math.Max(0, loads.Kw[b]) * cvr * (flow.VoltagePu[b] - 1));
        var feasible = spread.Min >= Low - 1e-9 && spread.Max <= High + 1e-9;
        return new(tap, spread, flow.SubstationLossesKw[s.Index], demand, feasible);
    }
}
