namespace SmartGrid.Core;

public enum PlanKind { Restoration, ManualRestoration, ReturnToNormal, Isolation, Relief }
public enum PlanStatus { Proposed, Executing, Completed, Aborted, Dismissed }
public enum StepStatus { Pending, Done, Failed }

/// <param name="Delay">Time from the previous step until this one has been carried out.</param>
public sealed record PlanStep(int Switch, bool Close, string Reason, TimeSpan Delay,
    StepStatus Status = StepStatus.Pending, DateTime? DoneAt = null);

/// <summary>An island that a restoration plan proposes for a part it cannot supply from the network.</summary>
/// <param name="Hours">How long the battery lasts, null when the sun covers the demand.</param>
public sealed record PlanIsland(string Battery, int Customers, int Left, double? Hours, IReadOnlyList<string> Start, IReadOnlyList<string> Return, bool Synchronizes);

public sealed record SwitchingPlan(
    int Id, PlanKind Kind, PlanStatus Status, DateTime CreatedAt, IReadOnlyList<PlanStep> Steps,
    int CustomersOutBefore, int CustomersOutAfter, double MaxLoadingAfter, double MinVoltageAfter,
    string? Note = null)
{
    /// <summary>Nodes this plan is the answer for: the part without supply, or the ends of switches out of their normal position.</summary>
    public int[] Core { get; init; } = [];
    /// <summary>
    /// Every node whose supply the plan counts on. Nobody else may switch there while it runs. Null in a plan
    /// saved by an older version, which counted on the whole network.
    /// </summary>
    public int[]? Area { get; init; }
    /// <summary>Substations that carry the area before or after the plan.</summary>
    public int[] Substations { get; init; } = [];
    /// <summary>Feeders it operates on, for people.</summary>
    public string Place { get; init; } = "";
    /// <summary>More could be done if another running plan did not hold a reserve.</summary>
    public bool Blocked { get; init; }
    /// <summary>A reserve exists for those left without supply, but the limits do not allow it.</summary>
    public bool Limited { get; init; }
    /// <summary>Customers that have supply before and after the plan, but not all the time in between.</summary>
    public int CustomersInterrupted { get; init; }
    /// <summary>Only in a plan that switches a place of work off.</summary>
    public WorkPlace? Work { get; init; }
    /// <summary>
    /// The sunniest hour with little demand, while the plan lasts. Null when nothing produces there, after sunset and in
    /// a plan that returns to the normal state.
    /// </summary>
    public ProductionCheck? Production { get; init; }
    /// <summary>Null when the settings of the protection are not known, and in a plan that returns to the normal state.</summary>
    public ProtectionCheck? Protection { get; init; }
    /// <summary>How many of the feeders concerned have a forecast. Null when there is none in the whole network.</summary>
    public DemandBasis? Demand { get; init; }
    /// <summary>A battery that can supply some of those the plan leaves without supply, as an island. Null when none can.</summary>
    public PlanIsland? Island { get; init; }
    /// <summary>The reserves that were there, with what came of each. Empty in a plan that does not restore supply, or that an older version has saved.</summary>
    public IReadOnlyList<PlanOption> Options { get; init; } = [];

    public bool IsActive => Status is PlanStatus.Proposed or PlanStatus.Executing;
}

/// <summary>The part of the network that a plan is made for. Everything else is left out of the calculation.</summary>
/// <param name="Core">See <see cref="SwitchingPlan.Core"/>.</param>
/// <param name="Substations">All that supply the surroundings of the core, including reserves of reserves.</param>
/// <param name="Locked">Node that another running plan counts on.</param>
public sealed record PlanScope(int[] Core, int[] Substations, Func<int, bool> Locked)
{
    /// <summary>What can influence a plan around these nodes, with <paramref name="topology"/> as the present state.</summary>
    /// <param name="rings">How many times the neighbours of what has been found are added.</param>
    /// <param name="switches">The switches to look at for neighbours, when it is known that the rest are too far away. By default all.</param>
    public static PlanScope Around(GridModel model, Topology topology, IEnumerable<int> core, Func<int, bool>? locked = null, int rings = 1,
        IReadOnlyList<int>? switches = null)
    {
        int[] nodes = [.. core.Distinct().Order()];
        var found = new HashSet<int>();
        foreach (var node in nodes)
        {
            Add(node);
            foreach (var sw in model.SwitchesAt(node)) Add(model.OtherNode(sw, node));
        }
        // A neighbour that is full can pass a part of its load on, so its own neighbours count too.
        for (var ring = 0; ring < rings; ring++)
        {
            var near = found.ToHashSet();
            foreach (var s in switches is null ? model.Switches : switches.Select(i => model.Switches[i]))
            {
                var (a, b) = (topology.NodeSubstation[s.Bus], topology.NodeSubstation[model.BranchNode(s.Branch)]);
                if (a == b || a < 0 || b < 0) continue;
                if (near.Contains(a)) found.Add(b);
                if (near.Contains(b)) found.Add(a);
            }
        }
        return new PlanScope(nodes, [.. found.Order()], locked ?? (_ => false));

        void Add(int node) { if (topology.NodeSubstation[node] is >= 0 and var s) found.Add(s); }
    }
}

public static class SwitchingPlanner
{
    public static readonly TimeSpan RemoteDelay = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan CrewTravel = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CrewOnSite = TimeSpan.FromMinutes(1);

    // A restored network may run closer to its limits than a normal one, but never past them.
    public const double MaxLoadingPercent = 100;
    public const double MinVoltagePu = 0.92;

    /// <summary>Calculations spent on moving load out of the way. A hopeless case would otherwise take as long as it is let.</summary>
    public const int ThoroughSearch = 2000, QuickSearch = 200;

    /// <summary>
    /// Fault location from passage indicators only: the fault lies in the section just beyond the last
    /// telemetered switch that carried fault current, up to the next telemetered switches.
    /// </summary>
    /// <param name="silent">True for a switch that would have reported the passage of fault current, and did not. By default every remote switch.</param>
    public static HashSet<int> Locate(GridModel model, bool[] closedBefore, Topology before, IReadOnlyCollection<int> indicators, Func<int, bool>? silent = null)
    {
        silent ??= sw => model.Switches[sw].Remote;
        var last = indicators.MaxBy(sw => before.PathToSource(model, DownstreamNode(model, before, sw)).Count());
        // The tripped breaker bounds the section even when it has no remote control.
        return Topology.Flood(model, closedBefore, [DownstreamNode(model, before, last)],
            sw => !silent(sw) && !indicators.Contains(sw));
    }

    /// <summary>Where <see cref="Locate"/> starts: the node right behind the last switch that saw the fault current.</summary>
    public static int Entry(GridModel model, Topology before, IReadOnlyCollection<int> indicators) =>
        DownstreamNode(model, before, indicators.MaxBy(sw => before.PathToSource(model, DownstreamNode(model, before, sw)).Count()));

    private static int DownstreamNode(GridModel model, Topology topology, int sw)
    {
        var s = model.Switches[sw];
        return topology.ParentSwitch[s.Bus] == sw ? s.Bus : model.BranchNode(s.Branch);
    }

    /// <summary>
    /// Isolates the suspected section and restores as many customers as limits allow.
    /// <paramref name="limits"/> should be made for the demand expected for the whole duration of the outage.
    /// </summary>
    /// <param name="faultNodes">All suspected nodes. Only those inside the core are isolated.</param>
    public static SwitchingPlan Restore(GridModel model, PlanScope scope, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        PlanLimits limits, bool allowManual, int id, DateTime now, int search = ThoroughSearch)
    {
        var before = Topology.Trace(model, closed, scope.Substations);
        var (found, limited, blocked) = RestorationSearch.Run(model, scope, before, closed, tags, faultNodes, limits, allowManual, search);
        var work = (bool[])closed.Clone();
        foreach (var step in found) work[step.Switch] = step.Close;
        var note = limited
            ? LimitedNote(model)
            : blocked
            ? L("Deo potrošača ostaje bez napona jer rezervni pravac koristi drugi plan. Novi predlog stiže kada se on završi.")
            : null;
        return Finish(model, scope, new SwitchingPlan(id, allowManual ? PlanKind.ManualRestoration : PlanKind.Restoration, PlanStatus.Proposed, now,
            [.. found.Select(s => new PlanStep(s.Switch, s.Close, s.Reason, model.Switches[s.Switch].Remote ? RemoteDelay : CrewTravel))],
            0, 0, 0, 0, note) { Blocked = blocked, Limited = limited }, before, closed, Topology.Trace(model, work, scope.Substations), limits);
    }

    /// <summary>
    /// Moves load away from a feeder or a transformer that is expected to be overloaded. Nobody has lost supply, so the
    /// fewest moves are looked for, and crews are sent only when it cannot be done by remote control.
    /// </summary>
    /// <param name="scope">Its only core node is the beginning of the feeder, or the busbar of the substation.</param>
    /// <returns>Without steps when there is nowhere to move the load to.</returns>
    public static SwitchingPlan Relieve(GridModel model, PlanScope scope, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        PlanLimits limits, int id, DateTime now, int search = ThoroughSearch)
    {
        var before = Topology.Trace(model, closed, scope.Substations);
        var found = Try(manual: false) ?? Try(manual: true);
        var work = (bool[])closed.Clone();
        foreach (var step in found ?? []) work[step.Switch] = step.Close;
        var place = model.IsBranchNode(scope.Core[0]) && before.NodeFeeder[scope.Core[0]] is >= 0 and var f ? L($"izvod {model.Feeders[f].Id}") : L($"transformator {model.Buses[scope.Core[0]].Name}");
        return Finish(model, scope, new SwitchingPlan(id, PlanKind.Relief, PlanStatus.Proposed, now, WorkPlanner.Timed(model, found ?? []), 0, 0, 0, 0,
            found is null ? L($"Za {place} nije nađeno prebacivanje koje bi sve vratilo u granice. Proveri da li potrošnja može da se smanji na drugi način.") : null) { Limited = found is null },
            before, closed, Topology.Trace(model, work, scope.Substations), limits);

        List<(int Switch, bool Close, string Reason)>? Try(bool manual)
        {
            if (RestorationSearch.Relieve(model, scope, before, closed, tags, faultNodes, limits, manual, search) is not { } steps) return null;
            var state = (bool[])closed.Clone();
            foreach (var (sw, close, _) in steps)
            {
                if (Interlock.Check(model, state, tags, faultNodes, sw, close) is not null) return null;
                state[sw] = close;
            }
            return steps;
        }
    }

    /// <summary>Adds what the plan means for the network and what it must not be disturbed in.</summary>
    internal static SwitchingPlan Finish(GridModel model, PlanScope scope, SwitchingPlan plan, Topology before, bool[] closed, Topology after, PlanLimits limits)
    {
        var ends = plan.Steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) }).Concat(scope.Core).ToList();
        var feeders = ends.SelectMany(n => new[] { before.NodeFeeder[n], after.NodeFeeder[n] }).Where(f => f >= 0).ToHashSet();
        var area = scope.Core.Where(n => n >= model.Buses.Count || !model.Buses[n].IsSource).ToHashSet();
        foreach (var topology in new[] { before, after })
            foreach (var node in topology.Order)
                if (feeders.Contains(topology.NodeFeeder[node])) area.Add(node);
        var worst = AffectedLimits(model, after, scope.Substations, plan.Steps, limits);
        return plan with
        {
            CustomersInterrupted = Interrupted(),
            CustomersOutBefore = CustomersOut(model, before, area), CustomersOutAfter = CustomersOut(model, after, area),
            MaxLoadingAfter = worst.Loading, MinVoltageAfter = worst.Voltage,
            Core = scope.Core, Area = [.. area.Order()],
            Substations = [.. area.SelectMany(n => new[] { before.NodeSubstation[n], after.NodeSubstation[n] }).Where(s => s >= 0).Distinct().Order()],
            Place = string.Join(", ", feeders.Order().Select(f => model.Feeders[f].Id)),
        };

        int Interrupted()
        {
            var stations = area.Where(n => !model.IsBranchNode(n) && model.Buses[n].Customers > 0 && before.IsLive(n) && after.IsLive(n)).ToList();
            var (work, lost) = ((bool[])closed.Clone(), new HashSet<int>());
            foreach (var step in plan.Steps)
            {
                work[step.Switch] = step.Close;
                if (step.Close) continue; // closing takes supply from nobody
                var topology = Topology.Trace(model, work, scope.Substations);
                lost.UnionWith(stations.Where(n => !topology.IsLive(n)));
            }
            return lost.Sum(n => model.Buses[n].Customers);
        }
    }

    internal static string LimitedNote(GridModel model) => model.Protections.Count == 0
        ? L("Deo potrošača ostaje bez napona jer bi rezervni pravac bio preopterećen ili bi napon pao ispod granice.")
        : L("Deo potrošača ostaje bez napona jer bi rezervni pravac bio preopterećen, napon bi pao ispod granice ili zaštita ne bi pouzdano videla kvar.");

    private static int CustomersOut(GridModel model, Topology topology, IEnumerable<int> nodes) =>
        nodes.Where(n => !model.IsBranchNode(n) && !topology.IsLive(n)).Sum(n => model.Buses[n].Customers);

    /// <summary>Worst loading and voltage on the feeders whose switches the plan operates.</summary>
    internal static (double Loading, double Voltage, bool Converged, double Unprotected) AffectedLimits(GridModel model, Topology after, IReadOnlyCollection<int> substations,
        IReadOnlyList<PlanStep> steps, PlanLimits limits) =>
        limits.After(after, substations, [.. steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) }).Where(after.IsLive)], protect: true) is var x
            ? (x.Loading, x.Voltage, x.Converged, x.Unprotected) : default;

    /// <summary>
    /// True when the plan can still be carried out from the present state, stays within limits and serves
    /// at least as many customers as a plan made now would.
    /// </summary>
    public static bool StillValid(GridModel model, PlanScope scope, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        PlanLimits limits, SwitchingPlan plan, SwitchingPlan fresh)
    {
        if (plan.Area is not { } area || fresh.Area is not { } known) return false;
        if (area.Any(scope.Locked)) return false;
        var work = (bool[])closed.Clone();
        foreach (var step in plan.Steps)
        {
            if (Interlock.Check(model, work, tags, faultNodes, step.Switch, step.Close) is not null) return false;
            work[step.Switch] = step.Close;
        }
        var substations = plan.Substations.Concat(scope.Substations).Distinct().ToList();
        var topology = Topology.Trace(model, work, substations);
        var others = area.Except(known).ToList(); // left as it is by the new plan
        if (CustomersOut(model, topology, known.Concat(others)) >
            fresh.CustomersOutAfter + CustomersOut(model, Topology.Trace(model, closed, substations), others)) return false;
        var worst = AffectedLimits(model, topology, substations, plan.Steps, limits);
        // Returning to the normal state is right whatever its protection is like.
        if (worst.Unprotected > 0 && plan.Kind != PlanKind.ReturnToNormal) return false;
        // It is made only to bring everything within the limits, so nothing less will do.
        if (plan.Kind == PlanKind.Relief) return worst.Converged && worst.Voltage >= MinVoltagePu && worst.Loading <= MaxLoadingPercent;
        return worst.Converged && worst.Voltage >= Math.Min(MinVoltagePu, fresh.MinVoltageAfter)
            && worst.Loading <= Math.Max(MaxLoadingPercent, fresh.MaxLoadingAfter);
    }

    /// <summary>
    /// True when the plan keeps within the limits also if none of the other running plans gets any further.
    /// </summary>
    public static bool FitsNow(GridModel model, bool[] closed, PlanLimits limits, SwitchingPlan plan)
    {
        var work = (bool[])closed.Clone();
        foreach (var step in plan.Steps) work[step.Switch] = step.Close;
        var worst = AffectedLimits(model, Topology.Trace(model, work, plan.Substations), plan.Substations, plan.Steps, limits);
        if (worst.Unprotected > 0 && plan.Kind != PlanKind.ReturnToNormal) return false;
        return worst.Converged && worst.Voltage >= Math.Min(MinVoltagePu, plan.MinVoltageAfter)
            && worst.Loading <= Math.Max(MaxLoadingPercent, plan.MaxLoadingAfter);
    }

    /// <summary>
    /// Orders the switching back to the normal state. Closings that need no interruption go first. Where
    /// supply must be broken to avoid a parallel, the crew is already in position before the break.
    /// A reserve stays closed while a ban keeps the normal supply open, so nobody loses voltage for good.
    /// </summary>
    /// <param name="switches">Switches out of their normal position that depend on each other. The rest has its own plan.</param>
    public static SwitchingPlan ReturnToNormal(GridModel model, PlanScope scope, IReadOnlyList<int> switches, bool[] closed, string?[] tags,
        PlanLimits limits, int id, DateTime now)
    {
        var before = Topology.Trace(model, closed, scope.Substations);
        var buses = scope.Substations.Length == 0 ? [] : model.Buses.Where(b => before.IsLive(b.Index)).ToList();
        var kept = new HashSet<int>();
        var part = new NetworkPart(model, Topology.Flood(model, closed, scope.Core).Union(before.Order), scope.Substations);
        var checker = new SupplyChecker(part, limits, [.. part.Switches.Select(s => closed[s])]);
        while (true)
        {
            var plan = ReturnToNormal(model, switches, closed, tags, kept, Fits, id, now);
            if (Darkened(plan) == 0) return Finish(model, scope, plan, before, closed, After(plan), limits);
            // Never empty: without any opening nobody can lose supply.
            kept.Add(plan.Steps.Where(s => !s.Close).Select(s => s.Switch)
                .MinBy(sw => Darkened(ReturnToNormal(model, switches, closed, tags, [.. kept, sw], Fits, id, now))));
        }

        // Closing a switch that leaves its surroundings without supply cannot overload anything.
        bool Fits(bool[] state, int sw) =>
            checker.At([.. part.Switches.Select(s => state[s])], part.NodeOf(model.Switches[sw].Bus)) is { Ok: true } or { Substation: < 0 };

        Topology After(SwitchingPlan plan)
        {
            var work = (bool[])closed.Clone();
            foreach (var step in plan.Steps) work[step.Switch] = step.Close;
            return Topology.Trace(model, work, scope.Substations);
        }

        int Darkened(SwitchingPlan plan)
        {
            var after = After(plan);
            return buses.Where(b => !after.IsLive(b.Index)).Sum(b => Math.Max(1, b.Customers));
        }
    }

    /// <param name="kept">Switches that stay closed although they are normally open.</param>
    /// <param name="fits">Whether the limits allow what is supplied through a switch that has just been closed.</param>
    private static SwitchingPlan ReturnToNormal(GridModel model, IReadOnlyList<int> switches, bool[] closed, string?[] tags, HashSet<int> kept,
        Func<bool[], int, bool> fits, int id, DateTime now)
    {
        var work = (bool[])closed.Clone();
        var steps = new List<PlanStep>();
        var none = new HashSet<int>();
        var pending = switches.Where(sw => tags[sw] is null && !kept.Contains(sw)).ToList();
        var skipped = switches.Count(sw => tags[sw] is not null);
        var crewInPosition = false;

        while (pending.Count > 0)
        {
            // A reserve must not take over in the meantime what it could not carry.
            var possible = Closings().ToList();
            var opened = pending.Where(sw => work[sw]).OrderByDescending(sw => model.Switches[sw].Remote).ToList();
            var closing = possible.Where(Fits).Cast<int?>().FirstOrDefault() ?? (opened.Count == 0 ? possible.Cast<int?>().FirstOrDefault() : null);
            if (closing is { } c)
            {
                Add(c, true, L("Osnovno uklopno stanje"), model.Switches[c].Remote ? RemoteDelay : crewInPosition ? CrewOnSite : CrewTravel);
                crewInPosition &= model.Switches[c].Remote; // it waits while others are operated remotely
                continue;
            }

            if (opened.Count == 0) break; // only closings blocked by tagged switches remain

            // The first one after which somebody gets the normal supply back at once.
            var o = opened.Cast<int?>().FirstOrDefault(sw => After(sw!.Value, () => Closings().Any(Fits))) ?? opened[0];
            var crewNext = After(o, () => Closings().Any(sw => !model.Switches[sw].Remote && Fits(sw)));
            Add(o, false, L("Osnovno uklopno stanje"), crewNext || !model.Switches[o].Remote ? CrewTravel : RemoteDelay);
            crewInPosition = crewNext;
        }

        var left = skipped + pending.Count + kept.Count;
        return new SwitchingPlan(id, PlanKind.ReturnToNormal, PlanStatus.Proposed, now, steps, 0, 0, 0, 0,
            left == 0 ? null : L($"Van plana ostaje {left} aparata zbog zabrane manipulacije{(kept.Count > 0 ? L(", jer bi inače deo potrošača ostao bez napona") : "")}."));

        IEnumerable<int> Closings() => pending.Where(sw => !work[sw] && Interlock.Check(model, work, tags, none, sw, true) is null)
            .OrderByDescending(sw => model.Switches[sw].Remote);

        bool Fits(int sw)
        {
            work[sw] = true;
            var result = fits(work, sw);
            work[sw] = false;
            return result;
        }

        // What has just been opened is not to be closed again.
        bool After(int opening, Func<bool> question)
        {
            work[opening] = false;
            pending.Remove(opening);
            var result = question();
            pending.Add(opening);
            work[opening] = true;
            return result;
        }

        void Add(int sw, bool close, string reason, TimeSpan delay)
        {
            work[sw] = close;
            pending.Remove(sw);
            steps.Add(new PlanStep(sw, close, reason, delay));
        }
    }
}
