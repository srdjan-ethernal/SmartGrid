namespace SmartGrid.Core;

/// <summary>What a new consumer or a charger of the given power does at the highest demand of the year.</summary>
/// <param name="Largest">The largest power within all the limits, rounded down to 10 kW.</param>
/// <param name="Reason">What limits a larger one; empty when nothing up to the end of the search does.</param>
public sealed record LoadCheck(DateTime At, double VoltageBefore, double VoltageAfter, double MinVoltage, string MinAt,
    double LoadingBefore, double Loading, string LoadingAt, bool Fits, double Largest, string Reason);

/// <summary>
/// Checks a new load in the normal state of the network, at the hour of a winter working day when its substation
/// is loaded most. Regulators settle as they would. Solar plants give nothing then.
/// </summary>
public static class LoadStudy
{
    public const double MinVoltagePu = 0.95, MaxLoadingPercent = 100;
    /// <summary>A working day in the middle of winter.</summary>
    internal static readonly DateTime Midwinter = new(2026, 1, 14);
    private const double SearchStepKw = 10;
    private const int SearchSteps = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <param name="promised">Power in kW by station that is approved but not in the network yet. What it takes is not free any more.</param>
    public static LoadCheck? Check(GridModel model, int bus, double kw, PlanConditions conditions, IReadOnlyDictionary<int, double>? promised = null)
    {
        var topology = Topology.Trace(model, model.NormalState());
        if (topology.NodeSubstation[bus] is not (>= 0 and var substation)) return null;
        var part = topology.Order.Where(n => !model.IsBranchNode(n) && topology.NodeSubstation[n] == substation).ToList();
        var at = Enumerable.Range(0, 96).Select(i => Midwinter + i * Interval).MaxBy(t => part.Sum(b => PlantStudy.UsualKw(model.Buses[b], t)));

        PowerFlowResult? Solve(double power, bool all = true)
        {
            var loads = PlantStudy.Loads(model, b => PlantStudy.UsualKw(model.Buses[b], at) + (b == bus ? power : 0) + (all ? promised?.GetValueOrDefault(b) ?? 0 : 0), _ => 0);
            var limits = new PlanLimits(model, topology, conditions with { Loads = loads });
            var taps = limits.Settle(model, topology, limits.Loads, [.. Enumerable.Range(0, model.Substations.Count)]);
            var flow = PowerFlow.Solve(model, topology, limits.Loads, taps, substation);
            return flow.SubstationConverged[substation] ? flow : null;
        }
        double Loading(PowerFlowResult flow) => Math.Max(flow.SubstationLoadingPercent[substation], PlanLimits.Worst(model, topology, flow, _ => true, substation).Loading);
        double Lowest(PowerFlowResult flow) => part.Where(b => !model.Buses[b].IsSource).Select(b => flow.VoltagePu[b]).DefaultIfEmpty(1).Min();

        if (Solve(0, all: false) is not { } present) return null;
        var (oldLoading, oldVoltage) = (Loading(present), Lowest(present));
        // When even the approved ones do not fit together, nothing is left for a new one.
        var before = Solve(0);
        string? Refusal(PowerFlowResult? flow)
        {
            if (flow is null) return L("proračun nema rešenje");
            // What is exceeded already without it is not its fault; only a further step counts.
            if (Lowest(flow) < Math.Min(MinVoltagePu, oldVoltage - 0.002)) return L("najniži napon");
            return Loading(flow) > Math.Max(MaxLoadingPercent, oldLoading + 0.5) ? L("opterećenje") : null;
        }

        var (low, high) = (0, SearchSteps);
        var reason = Refusal(before);
        if (reason is null)
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                if (Refusal(Solve(middle * SearchStepKw)) is { } refusal) (high, reason) = (middle, refusal); else low = middle;
            }
        if (Solve(kw) is not { } after)
            return new(at, (before ?? present).VoltagePu[bus], double.NaN, double.NaN, "", oldLoading, double.NaN, "", false, low * SearchStepKw, reason ?? "");
        var lowest = part.Where(b => !model.Buses[b].IsSource).MinBy(b => after.VoltagePu[b]);
        var hottest = model.Branches.Where(b => topology.NodeSubstation[model.BranchNode(b.Index)] == substation).MaxBy(b => after.LoadingPercent[b.Index]);
        var (transformer, line) = (after.SubstationLoadingPercent[substation], hottest is null ? 0 : after.LoadingPercent[hottest.Index]);
        return new(at, (before ?? present).VoltagePu[bus], after.VoltagePu[bus], after.VoltagePu[lowest], model.Buses[lowest].Id, oldLoading,
            Math.Max(transformer, line), transformer >= line ? model.Substations[substation].Name : hottest!.Id, Refusal(after) is null, low * SearchStepKw, reason ?? "");
    }
}
