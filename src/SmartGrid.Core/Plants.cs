namespace SmartGrid.Core;

/// <summary>
/// A period in which a plant was not allowed to deliver all it could. A plant has at most one at a time, and every
/// change of the limit starts a new one.
/// </summary>
/// <param name="Percent">Of the approved power. Zero also when it is disconnected.</param>
/// <param name="Disconnected">Separated from the network, not only without output. Needed before people work there.</param>
/// <param name="Plan">The switching plan that needed it, 0 when a person decided.</param>
/// <param name="EnergyKwh">What could have been delivered meanwhile and was not. An estimate.</param>
public sealed record Curtailment(Guid Id, string Plant, string Name, double Kw, double Percent, bool Disconnected, string Reason, string User,
    DateTime StartedAt, DateTime? EndedAt = null, double EnergyKwh = 0, int Plan = 0, int Version = 0)
{
    public string Text => Disconnected ? L("isključena") : L($"ograničena na {Percent:0} %");
}

/// <summary>
/// With equipment the system sends nothing to a plant. It says what should be agreed with its operator, and a person
/// records that it was.
/// </summary>
/// <param name="Percent">100 asks for the end of the limitation.</param>
public sealed record PlantRequest(double Percent, string Reason, int Plan);

/// <param name="Kw">What it delivers: measured when there is a measurement, otherwise estimated.</param>
/// <param name="PossibleKw">What it could deliver now without a limitation. An estimate.</param>
/// <param name="ReturnsAt">It waits after an interruption before it delivers again.</param>
public sealed record PlantStatus(double Kw, double PossibleKw, double? MeasuredKw, Curtailment? Limit, PlantRequest? Request, DateTime? ReturnsAt);

/// <param name="Percent">Of the approved power.</param>
public sealed record PlantLimit(string Plant, string Name, double Percent);

/// <summary>The network at the moment of the highest production that has to be expected.</summary>
/// <param name="Limits">What the plants have to be limited to. Empty when everything is within the limits, or when limiting them does not help.</param>
/// <param name="Solved">False when the limits are exceeded even with these plants off, for example because of the plants on roofs.</param>
/// <param name="VoltageAfter">With the plants limited.</param>
public sealed record ProductionCheck(DateTime At, double ProductionKw, double DemandKw, double Voltage, double Loading, IReadOnlyList<PlantLimit> Limits, bool Solved,
    double VoltageAfter, double LoadingAfter)
{
    public bool Fits => Solved && Limits.Count == 0;
}

/// <summary>One moment of the forecast.</summary>
/// <param name="SubstationKw">Negative when energy flows into the network above.</param>
public sealed record ProductionPoint(DateTime Time, double ProductionKw, double DemandKw, double SubstationKw, double MaxVoltage, string MaxAt, double MinVoltage, double Loading);

/// <summary>Whether a new plant fits the network in its normal state.</summary>
/// <param name="Change">Change of the voltage at the station when the plant starts or stops, in percent, before the regulators react.</param>
/// <param name="Largest">The largest power within all the limits, rounded down.</param>
/// <param name="Reason">What limits a larger one.</param>
public sealed record ConnectionCheck(DateTime At, double VoltageBefore, double VoltageAfter, double MaxVoltage, string MaxAt, double Change,
    double Loading, string LoadingAt, double SubstationKw, bool Fits, double Largest, string Reason);

/// <summary>How much the plants may deliver, for planning. The present state is in the engine.</summary>
/// <param name="Percent">Per plant, the limit that holds now. Zero for a disconnected one.</param>
/// <param name="Sky">Forecast of the clouds; where it says nothing the sky is clear, which is the most that can be expected.</param>
public sealed record ProductionInput(DateTime From, TimeSpan Horizon, double[] Percent, DemandOutlook Demand, IReadOnlyList<WeatherWindow>? Sky = null)
{
    /// <summary>Sun at the time, under the forecast clouds.</summary>
    public double Solar(DateTime t) => SmartGrid.Core.Demand.SolarFactor(t) * (Cloud(t) is { } c ? WeatherWindow.SkyFactor(c) : 1);

    public double? Cloud(DateTime t) => Sky?.FirstOrDefault(w => w.From <= t && t < w.To && w.CloudPercent is not null)?.CloudPercent;

    /// <summary>The forecast says something of the clouds in the period.</summary>
    public bool Cloudy => Sky?.Any(w => w.CloudPercent is not null && w.To > From && w.From < From + Horizon) == true;
}

/// <summary>
/// Checks for a sunny hour with little demand. The checks for the highest demand leave the plants out, because they
/// cannot be counted on; here they are the problem.
/// </summary>
public static class PlantStudy
{
    /// <summary>As far above the nominal voltage as <see cref="SwitchingPlanner.MinVoltagePu"/> is below it.</summary>
    public const double MaxVoltagePu = 1.08;
    public const double MaxLoadingPercent = 100;
    /// <summary>Demand on a quiet day compared with the usual one. An assumption, there are no data for it.</summary>
    public const double QuietDay = 0.7;
    /// <summary>How long inverters wait after the voltage has returned. An assumption, the rules of the utility decide.</summary>
    public static readonly TimeSpan ReturnDelay = TimeSpan.FromMinutes(5);
    /// <summary>Limits are agreed by telephone, so they are round figures.</summary>
    private const int Step = 5;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private sealed record State(double Voltage, double Loading, bool Converged)
    {
        public bool Within(double voltage, double loading) => Converged && Voltage <= voltage && Loading <= loading;
    }

    /// <summary>The state after a plan, or the present one when nothing changes.</summary>
    /// <param name="before">The same part of the network without the plan. What is exceeded already there is not its fault. Null for the present state.</param>
    /// <param name="nodes">Feeders at these nodes are checked. Empty for everything that <paramref name="after"/> was traced from.</param>
    /// <param name="demand">Part of the usual demand.</param>
    /// <returns>Null when nothing there produces.</returns>
    public static ProductionCheck? Check(GridModel model, Topology? before, Topology after, IReadOnlyCollection<int> substations, IReadOnlyList<int> nodes,
        PlanConditions conditions, ProductionInput input, double demand = QuietDay)
    {
        var feeders = nodes.Select(n => after.NodeFeeder[n]).Where(f => f >= 0).ToHashSet();
        var part = after.Order.Where(n => !model.IsBranchNode(n) && substations.Contains(after.NodeSubstation[n]) && (feeders.Count == 0 || feeders.Contains(after.NodeFeeder[n]))).ToList();
        var plants = part.SelectMany(model.PlantsAt).Where(p => input.Percent[p.Index] > 0).ToList();
        if (plants.Count == 0 && part.All(b => model.Buses[b].PvKwp <= 0)) return null;

        var full = input.Percent;
        var at = Enumerable.Range(0, (int)(input.Horizon / Interval) + 1).Select(i => input.From + i * Interval).MaxBy(t => Surplus(t));
        var solar = input.Solar(at);
        if (solar <= 0) return null;
        int[] ends = [.. nodes.Where(after.IsLive)];
        double[] Cut(double percent) => [.. full.Select(p => Math.Min(p, percent))];
        var now = Solve(after, ends, full);
        var (voltage, loading) = (MaxVoltagePu, MaxLoadingPercent);
        if (before is not null && !now.Within(voltage, loading))
        {
            var old = Solve(before, [.. nodes.Where(before.IsLive)], full);
            // A small change of what is exceeded anyway is nothing to act upon.
            if (old.Converged) (voltage, loading) = (Math.Max(voltage, old.Voltage + 0.002), Math.Max(loading, old.Loading + 1));
        }
        var (production, used) = (part.Sum(b => Production(b, solar, full)), part.Sum(b => Used(b, at)));
        if (now.Within(voltage, loading)) return new(at, production, used, now.Voltage, now.Loading, [], true, now.Voltage, now.Loading);
        var none = plants.Count == 0 ? now : Solve(after, ends, Cut(0));
        if (!none.Within(voltage, loading)) return new(at, production, used, now.Voltage, now.Loading, [], false, now.Voltage, now.Loading);

        var (low, high, best) = (0, 100 / Step, none);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (Solve(after, ends, Cut(middle * Step)) is var state && state.Within(voltage, loading)) (low, best) = (middle, state); else high = middle;
        }
        // One limit for all is fair only among those that make the trouble. The others are set free again.
        var limits = Cut(low * Step);
        foreach (var p in plants.Where(p => full[p.Index] > limits[p.Index]).OrderBy(p => p.Kw))
        {
            var limit = limits[p.Index];
            limits[p.Index] = full[p.Index];
            if (Solve(after, ends, limits) is var state && state.Within(voltage, loading)) best = state; else limits[p.Index] = limit;
        }
        // A plant that is limited more already stays as it is.
        return new(at, production, used, now.Voltage, now.Loading,
            [.. plants.Where(p => full[p.Index] > limits[p.Index]).Select(p => new PlantLimit(p.Id, p.Name, limits[p.Index]))], true, best.Voltage, best.Loading);

        double Surplus(DateTime t) => input.Solar(t) is var s && s <= 0 ? double.NegativeInfinity : part.Sum(b => Production(b, s, full) - Used(b, t));
        double Used(int b, DateTime t) => input.Demand.Kw(model.Buses[b], t) * demand;
        double Production(int b, double s, double[] percent) => model.Buses[b].PvKwp * s
            + model.PlantsAt(b).Sum(p => Math.Min(p.PossibleKw(s), p.Kw * percent[p.Index] / 100));

        State Solve(Topology topology, int[] at_, double[] percent)
        {
            var loads = Loads(model, b => Used(b, at), b => Production(b, solar, percent));
            var result = new PlanLimits(model, topology, conditions with { Loads = loads }).After(topology, substations, at_);
            return new(result.Highest, result.Loading, result.Converged);
        }
    }

    internal static double UsualKw(Bus b, DateTime time) => b.PeakKw * Demand.Factor(b.Profile, time);

    internal static BusLoads Loads(GridModel model, Func<int, double> demand, Func<int, double> production)
    {
        var (kw, kvar) = (new double[model.Buses.Count], new double[model.Buses.Count]);
        foreach (var b in model.Buses)
        {
            var used = demand(b.Index);
            // Plants deliver only active power. What they could do for the voltage with reactive power is not counted on.
            (kw[b.Index], kvar[b.Index]) = (used - production(b.Index), used * Math.Tan(Math.Acos(b.PowerFactor)));
        }
        return new BusLoads(kw, kvar);
    }

    /// <summary>The next hours of one substation under the forecast clouds, or a clear sky, which is the most that can be expected, with the expected demand.</summary>
    public static IReadOnlyList<ProductionPoint> Forecast(GridModel model, Topology topology, int substation, PlanConditions conditions, ProductionInput input)
    {
        var part = topology.Order.Where(n => !model.IsBranchNode(n) && topology.NodeSubstation[n] == substation).ToList();
        var points = new List<ProductionPoint>();
        for (var t = input.From; t <= input.From + input.Horizon; t += TimeSpan.FromMinutes(30))
        {
            var (time, solar) = (t, input.Solar(t));
            double Production(int b) => model.Buses[b].PvKwp * solar + model.PlantsAt(b).Sum(p => Math.Min(p.PossibleKw(solar), p.Kw * input.Percent[p.Index] / 100));
            double Used(int b) => input.Demand.Kw(model.Buses[b], time);
            var loads = Loads(model, Used, Production);
            var limits = new PlanLimits(model, topology, conditions with { Loads = loads });
            var flow = limits.Solve(model, topology, limits.Loads, substation);
            if (!flow.Converged) continue;
            var (highest, lowest) = (part.MaxBy(b => flow.VoltagePu[b]), part.MinBy(b => flow.VoltagePu[b]));
            points.Add(new(t, part.Sum(Production), part.Sum(Used), flow.SubstationKw[substation], flow.VoltagePu[highest], model.Buses[highest].Id, flow.VoltagePu[lowest],
                PlanLimits.Worst(model, topology, flow, _ => true, substation).Loading));
        }
        return points;
    }

    /// <summary>Sunny days in the middle of the year, when a new plant makes the most trouble.</summary>
    internal static readonly DateTime Midsummer = new(2026, 6, 21);

    /// <summary>A new plant at a station, with every other plant at full power and little demand. Only the normal state is checked.</summary>
    /// <param name="maxVoltage">Highest voltage allowed anywhere in the network of the substation.</param>
    /// <param name="maxChange">Allowed change of the voltage at the station in percent.</param>
    /// <param name="promised">Plants in kW by station that are approved but not in the network yet.</param>
    /// <returns>Null when the station has no supply in the normal state or the calculation has no solution without the plant.</returns>
    public static ConnectionCheck? CheckConnection(GridModel model, int bus, double kw, double maxVoltage, double maxChange, PlanConditions conditions,
        IReadOnlyDictionary<int, double>? promised = null)
    {
        var topology = Topology.Trace(model, model.NormalState());
        if (topology.NodeSubstation[bus] is not (>= 0 and var substation)) return null;
        var part = topology.Order.Where(n => !model.IsBranchNode(n) && topology.NodeSubstation[n] == substation).ToList();
        // Around noon, whatever the size of the new plant, so that checks of different sizes can be compared.
        var day = Enumerable.Range(0, 96).Select(i => Midsummer + i * Interval).ToList();
        var top = day.Max(Demand.SolarFactor);
        var at = day.Where(t => Demand.SolarFactor(t) >= 0.9 * top).MaxBy(t => part.Sum(b => Own(b, Demand.SolarFactor(t)) - UsualKw(model.Buses[b], t) * QuietDay));
        var solar = Demand.SolarFactor(at);
        double Own(int b, double s) => model.Buses[b].PvKwp * s + model.PlantsAt(b).Sum(p => p.PossibleKw(s));

        (PowerFlowResult Flow, double Change)? Solve(double power, bool all = true)
        {
            var loads = Loads(model, b => UsualKw(model.Buses[b], at) * QuietDay, b => Own(b, solar) + (b == bus ? power : 0) + (all ? promised?.GetValueOrDefault(b) ?? 0 : 0));
            var limits = new PlanLimits(model, topology, conditions with { Loads = loads });
            var taps = limits.Settle(model, topology, limits.Loads, [.. Enumerable.Range(0, model.Substations.Count)]);
            var flow = PowerFlow.Solve(model, topology, limits.Loads, taps, substation);
            if (!flow.Converged) return null;
            // The plant stops while the regulators still stand as they did with it.
            var stopped = PowerFlow.Solve(model, topology, limits.Loads with { Kw = [.. limits.Loads.Kw.Select((v, i) => i == bus ? v + power : v)] }, taps, substation);
            return stopped.Converged ? (flow, Math.Abs(flow.VoltagePu[bus] - stopped.VoltagePu[bus]) * 100) : null;
        }

        if (Solve(0, all: false) is not { } present) return null;
        var old = PlanLimits.Worst(model, topology, present.Flow, _ => true, substation).Loading;
        var before = Solve(0);
        string? Refusal((PowerFlowResult Flow, double Change)? state)
        {
            if (state is not { } s) return L("proračun nema rešenje");
            var loading = PlanLimits.Worst(model, topology, s.Flow, _ => true, substation).Loading;
            return s.Change > maxChange ? L("promena napona") : part.Max(b => s.Flow.VoltagePu[b]) > maxVoltage ? L("najviši napon")
                : loading > Math.Max(MaxLoadingPercent, old + 0.5) ? L("opterećenje") : null;
        }

        var (low, high) = (0, 1000); // in steps of 50 kW
        var reason = Refusal(before);
        if (reason is null)
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                if (Refusal(Solve(middle * 50)) is { } refusal) (high, reason) = (middle, refusal); else low = middle;
            }
        if (Solve(kw) is not { } after)
            return new(at, (before ?? present).Flow.VoltagePu[bus], double.NaN, double.NaN, "", double.NaN, double.NaN, "", double.NaN, false, low * 50, reason ?? "");
        var highest = part.MaxBy(b => after.Flow.VoltagePu[b]);
        var hottest = model.Branches.Where(b => topology.NodeSubstation[model.BranchNode(b.Index)] == substation).MaxBy(b => after.Flow.LoadingPercent[b.Index]);
        var transformer = after.Flow.SubstationLoadingPercent[substation];
        var onLine = hottest is null ? 0 : after.Flow.LoadingPercent[hottest.Index];
        return new(at, (before ?? present).Flow.VoltagePu[bus], after.Flow.VoltagePu[bus], after.Flow.VoltagePu[highest], model.Buses[highest].Id, after.Change,
            Math.Max(transformer, onLine), transformer > onLine ? model.Substations[substation].Name : hottest!.Id, after.Flow.SubstationKw[substation],
            Refusal(after) is null, low * 50, reason ?? "");
    }
}
