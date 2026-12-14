namespace SmartGrid.Core;

public enum PlanKind { Restoration, ManualRestoration, ReturnToNormal }
public enum PlanStatus { Proposed, Executing, Completed, Aborted, Dismissed }
public enum StepStatus { Pending, Done, Failed }

/// <param name="Delay">Time from the previous step until this one has been carried out.</param>
public sealed record PlanStep(int Switch, bool Close, string Reason, TimeSpan Delay,
    StepStatus Status = StepStatus.Pending, DateTime? DoneAt = null);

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

    public bool IsActive => Status is PlanStatus.Proposed or PlanStatus.Executing;
}

/// <summary>The part of the network that a plan is made for. Everything else is left out of the calculation.</summary>
/// <param name="Core">See <see cref="SwitchingPlan.Core"/>.</param>
/// <param name="Substations">All that supply the surroundings of the core, including reserves of reserves.</param>
/// <param name="Locked">Node that another running plan counts on.</param>
public sealed record PlanScope(int[] Core, int[] Substations, Func<int, bool> Locked)
{
    /// <summary>What can influence a plan around these nodes, with <paramref name="topology"/> as the present state.</summary>
    public static PlanScope Around(GridModel model, Topology topology, IEnumerable<int> core, Func<int, bool>? locked = null)
    {
        int[] nodes = [.. core.Distinct().Order()];
        var found = new HashSet<int>();
        foreach (var node in nodes)
        {
            Add(node);
            foreach (var sw in model.SwitchesAt(node)) Add(model.OtherNode(sw, node));
        }
        // A neighbour that is full can pass a part of its load on, so its own neighbours count too.
        var near = found.ToHashSet();
        foreach (var s in model.Switches)
        {
            var (a, b) = (topology.NodeSubstation[s.Bus], topology.NodeSubstation[model.BranchNode(s.Branch)]);
            if (a == b || a < 0 || b < 0) continue;
            if (near.Contains(a)) found.Add(b);
            if (near.Contains(b)) found.Add(a);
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

    private sealed record Candidate(int Switch, double Loading, double Voltage, bool Preferred);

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

    private static int DownstreamNode(GridModel model, Topology topology, int sw)
    {
        var s = model.Switches[sw];
        return topology.ParentSwitch[s.Bus] == sw ? s.Bus : model.BranchNode(s.Branch);
    }

    /// <summary>
    /// Isolates the suspected section and restores as many customers as limits allow.
    /// <paramref name="loads"/> should be the demand expected for the whole duration of the outage.
    /// </summary>
    /// <param name="faultNodes">All suspected nodes. Only those inside the core are isolated.</param>
    public static SwitchingPlan Restore(GridModel model, PlanScope scope, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        BusLoads loads, int[] taps, bool allowManual, int id, DateTime now)
    {
        var before = Trace(closed);
        var work = (bool[])closed.Clone();
        var steps = new List<PlanStep>();
        bool Usable(int sw) => model.Switches[sw].IsOperable && tags[sw] is null && (allowManual || model.Switches[sw].Remote);

        var zone = Topology.Flood(model, work, scope.Core.Where(faultNodes.Contains), sw => !Usable(sw));
        foreach (var sw in zone.SelectMany(model.SwitchesAt).Distinct().Order())
            if (work[sw] && Usable(sw)) Add(sw, false, "Izolacija kvara");

        while (RestoreOneIsland()) { }

        // What is still dark outside the isolated section although a reserve exists was left out because of limits.
        var dark = DeadIslands();
        var blocked = dark.Any(island => LiveTies(work, Trace(work), island, locked: true).Any());
        var note = dark.Any(island => HasLiveTie(work, island))
            ? "Deo potrošača ostaje bez napona jer bi rezervni pravac bio preopterećen ili bi napon pao ispod granice."
            : blocked
            ? "Deo potrošača ostaje bez napona jer rezervni pravac koristi drugi plan. Novi predlog stiže kada se on završi."
            : null;
        return Finish(model, scope, new SwitchingPlan(id, allowManual ? PlanKind.ManualRestoration : PlanKind.Restoration, PlanStatus.Proposed,
            now, steps, 0, 0, 0, 0, note) { Blocked = blocked }, before, Trace(work), loads, taps);

        Topology Trace(bool[] state) => Topology.Trace(model, state, scope.Substations);

        void Add(int sw, bool close, string reason)
        {
            work[sw] = close;
            steps.Add(new PlanStep(sw, close, reason, model.Switches[sw].Remote ? RemoteDelay : CrewTravel));
        }

        bool RestoreOneIsland()
        {
            var islands = DeadIslands();
            foreach (var island in islands)
            {
                if (BestTie(work, island) is { } tie)
                {
                    Add(tie.Switch, true, tie.Preferred ? "Napajanje po osnovnom pravcu" : "Napajanje po rezervnom pravcu");
                    return true;
                }
            }

            // The whole island does not fit on any single tie: split it and serve the larger feasible part.
            foreach (var island in islands)
            {
                var parts = new List<(int Split, HashSet<int> Nodes, int Customers)>();
                foreach (var s in island.SelectMany(model.SwitchesAt).Distinct().Order().Select(i => model.Switches[i]))
                {
                    if (!work[s.Index] || !Usable(s.Index) || !island.Contains(s.Bus)) continue;
                    var trial = (bool[])work.Clone();
                    trial[s.Index] = false;
                    foreach (var seed in new[] { s.Bus, model.BranchNode(s.Branch) })
                    {
                        var part = Topology.Flood(model, trial, [seed]);
                        if (Customers(part) is > 0 and var customers && HasLiveTie(trial, part)) parts.Add((s.Index, part, customers));
                    }
                }

                (int Split, Candidate Tie, int Customers)? best = null;
                foreach (var part in parts.OrderByDescending(p => p.Customers))
                {
                    if (best is not null && part.Customers < best.Value.Customers) break;
                    var trial = (bool[])work.Clone();
                    trial[part.Split] = false;
                    if (BestTie(trial, part.Nodes) is { } tie && (best is null || tie.Loading < best.Value.Tie.Loading))
                        best = (part.Split, tie, part.Customers);
                }
                if (best is { } b)
                {
                    Add(b.Split, false, "Podela ostrva zbog ograničenja rezerve");
                    Add(b.Tie.Switch, true, "Napajanje po rezervnom pravcu");
                    return true;
                }
            }
            return islands.Any(ShiftLoadFor);
        }

        // Neighbouring feeder is full: move a live section from it to a third one, then serve the island.
        // Only remote switches qualify, so the moved customers see nothing but a momentary interruption.
        bool ShiftLoadFor(HashSet<int> island)
        {
            var topology = Trace(work);
            bool Remote(Switch s) => s.Remote && tags[s.Index] is null && !scope.Locked(s.Bus) && !scope.Locked(model.BranchNode(s.Branch));
            var ties = model.Switches.Where(s => !work[s.Index] && Remote(s)
                && topology.IsLive(s.Bus) && topology.IsLive(model.BranchNode(s.Branch))).ToList();

            // Relief is useful only where the island could be connected: at the same feeder or transformer.
            var neighbours = LiveTies(work, topology, island).Select(t => topology.NodeSubstation[t.LiveNode]).ToHashSet();
            (int Open, int Close, Candidate Tie, int Interrupted)? best = null;
            foreach (var s in model.Switches.Where(s => work[s.Index] && Remote(s) && topology.IsLive(s.Bus)
                && neighbours.Contains(topology.NodeSubstation[s.Bus])))
            {
                var opened = (bool[])work.Clone();
                opened[s.Index] = false;
                var part = Topology.Flood(model, opened, [DownstreamNode(model, topology, s.Index)]);
                var interrupted = Customers(part);
                if (interrupted == 0 || best?.Interrupted < interrupted) continue;
                foreach (var t in ties)
                {
                    if (part.Contains(t.Bus) == part.Contains(model.BranchNode(t.Branch))) continue;
                    var moved = (bool[])opened.Clone();
                    moved[t.Index] = true;
                    if (CheckSupply(model, Trace(moved), t.Bus, loads, taps) is not { Ok: true } || BestTie(moved, island) is not { } tie) continue;
                    if (best is null || interrupted < best.Value.Interrupted || tie.Loading < best.Value.Tie.Loading)
                        best = (s.Index, t.Index, tie, interrupted);
                }
            }
            if (best is not { } b) return false;
            Add(b.Open, false, "Prebacivanje opterećenja na susedni izvod");
            Add(b.Close, true, "Prebacivanje opterećenja na susedni izvod");
            Add(b.Tie.Switch, true, "Napajanje po rezervnom pravcu");
            return true;
        }

        List<HashSet<int>> DeadIslands()
        {
            var topology = Trace(work);
            var seen = new HashSet<int>(zone);
            var result = new List<HashSet<int>>();
            foreach (var node in scope.Core)
            {
                if (topology.IsLive(node) || seen.Contains(node)) continue;
                var island = Topology.Flood(model, work, [node]);
                seen.UnionWith(island);
                if (Customers(island) > 0 && !island.Overlaps(zone)) result.Add(island);
            }
            return [.. result.OrderByDescending(Customers)];
        }

        int Customers(HashSet<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers);

        bool HasLiveTie(bool[] state, HashSet<int> island) => LiveTies(state, Trace(state), island).Any();

        // Open switches between the island and the live network.
        IEnumerable<(Switch Switch, int LiveNode)> LiveTies(bool[] state, Topology topology, HashSet<int> island, bool locked = false)
        {
            foreach (var node in island)
            {
                foreach (var sw in model.SwitchesAt(node))
                {
                    if (state[sw] || !Usable(sw)) continue;
                    var other = model.OtherNode(sw, node);
                    if (!zone.Contains(node) && !zone.Contains(other) && topology.IsLive(other) && scope.Locked(other) == locked) yield return (model.Switches[sw], other);
                }
            }
        }

        Candidate? BestTie(bool[] state, HashSet<int> island)
        {
            Candidate? best = null;
            foreach (var (s, liveNode) in LiveTies(state, Trace(state), island).OrderBy(t => t.Switch.Index))
            {
                var trial = (bool[])state.Clone();
                trial[s.Index] = true;
                var supply = CheckSupply(model, Trace(trial), liveNode, loads, taps);
                if (!supply.Ok) continue;
                var candidate = new Candidate(s.Index, supply.Loading, supply.Voltage, s.NormallyClosed);
                if (best is null || (candidate.Preferred && !best.Preferred) ||
                    (candidate.Preferred == best.Preferred && candidate.Loading < best.Loading))
                    best = candidate;
            }
            return best;
        }
    }

    /// <summary>Adds what the plan means for the network and what it must not be disturbed in.</summary>
    private static SwitchingPlan Finish(GridModel model, PlanScope scope, SwitchingPlan plan, Topology before, Topology after, BusLoads loads, int[] taps)
    {
        var ends = plan.Steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) }).Concat(scope.Core).ToList();
        var feeders = ends.SelectMany(n => new[] { before.NodeFeeder[n], after.NodeFeeder[n] }).Where(f => f >= 0).ToHashSet();
        var area = scope.Core.Where(n => n >= model.Buses.Count || !model.Buses[n].IsSource).ToHashSet();
        foreach (var topology in new[] { before, after })
            foreach (var node in topology.Order)
                if (feeders.Contains(topology.NodeFeeder[node])) area.Add(node);
        var limits = AffectedLimits(model, after, plan.Steps, loads, taps);
        return plan with
        {
            CustomersOutBefore = CustomersOut(model, before, area), CustomersOutAfter = CustomersOut(model, after, area),
            MaxLoadingAfter = limits.Loading, MinVoltageAfter = limits.Voltage,
            Core = scope.Core, Area = [.. area.Order()],
            Substations = [.. area.SelectMany(n => new[] { before.NodeSubstation[n], after.NodeSubstation[n] }).Where(s => s >= 0).Distinct().Order()],
            Place = string.Join(", ", feeders.Order().Select(f => model.Feeders[f].Id)),
        };
    }

    private static int CustomersOut(GridModel model, Topology topology, IEnumerable<int> nodes) =>
        nodes.Where(n => !model.IsBranchNode(n) && !topology.IsLive(n)).Sum(n => model.Buses[n].Customers);

    /// <summary>
    /// Limits along the feeder and transformer that supply the node. Trouble elsewhere in a large network
    /// must not stop a restoration that has nothing to do with it.
    /// </summary>
    private static (bool Ok, double Loading, double Voltage) CheckSupply(GridModel model, Topology topology, int node, BusLoads loads, int[] taps)
    {
        var substation = topology.NodeSubstation[node];
        var flow = VoltageRegulator.SolveSettled(model, topology, loads, taps, onlySubstation: substation);
        var (loading, voltage) = Limits(model, topology, flow, f => f == topology.NodeFeeder[node], s => s == substation);
        return (flow.Converged && loading <= MaxLoadingPercent && voltage >= MinVoltagePu, loading, voltage);
    }

    private static (double Loading, double Voltage) Limits(GridModel model, Topology topology, PowerFlowResult flow,
        Func<int, bool> feeder, Func<int, bool> substation)
    {
        double loading = 0, voltage = double.PositiveInfinity;
        foreach (var node in topology.Order)
        {
            if (topology.NodeFeeder[node] is var f && f >= 0 && !feeder(f)) continue;
            if (!substation(topology.NodeSubstation[node])) continue;
            if (model.IsBranchNode(node)) loading = Math.Max(loading, flow.LoadingPercent[model.BranchOfNode(node)]);
            else voltage = Math.Min(voltage, flow.VoltagePu[node]);
        }
        foreach (var s in model.Substations.Where(s => substation(s.Index))) loading = Math.Max(loading, flow.SubstationLoadingPercent[s.Index]);
        return (loading, voltage);
    }

    /// <summary>Worst loading and voltage on the feeders whose switches the plan operates.</summary>
    private static (double Loading, double Voltage, bool Converged) AffectedLimits(GridModel model, Topology after,
        IReadOnlyList<PlanStep> steps, BusLoads loads, int[] taps)
    {
        var nodes = steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) })
            .Where(after.IsLive).ToList();
        var feeders = nodes.Select(n => after.NodeFeeder[n]).ToHashSet();
        var substations = nodes.Count > 0 ? nodes.Select(n => after.NodeSubstation[n]).ToHashSet()
            : after.NodeSubstation.Where(s => s >= 0).ToHashSet();
        var result = (Loading: 0.0, Voltage: double.PositiveInfinity, Converged: true);
        foreach (var substation in substations)
        {
            var flow = VoltageRegulator.SolveSettled(model, after, loads, taps, onlySubstation: substation);
            var (loading, voltage) = Limits(model, after, flow, f => nodes.Count == 0 || feeders.Contains(f), s => s == substation);
            result = (Math.Max(result.Loading, loading), Math.Min(result.Voltage, voltage), result.Converged && flow.Converged);
        }
        return result;
    }

    /// <summary>
    /// True when the plan can still be carried out from the present state, stays within limits and serves
    /// at least as many customers as a plan made now would.
    /// </summary>
    public static bool StillValid(GridModel model, PlanScope scope, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        BusLoads loads, int[] taps, SwitchingPlan plan, SwitchingPlan fresh)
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
        var limits = AffectedLimits(model, topology, plan.Steps, loads, taps);
        return limits.Converged && limits.Voltage >= Math.Min(MinVoltagePu, fresh.MinVoltageAfter)
            && limits.Loading <= Math.Max(MaxLoadingPercent, fresh.MaxLoadingAfter);
    }

    /// <summary>
    /// True when the plan keeps within the limits also if none of the other running plans gets any further.
    /// </summary>
    public static bool FitsNow(GridModel model, bool[] closed, BusLoads loads, int[] taps, SwitchingPlan plan)
    {
        var work = (bool[])closed.Clone();
        foreach (var step in plan.Steps) work[step.Switch] = step.Close;
        var limits = AffectedLimits(model, Topology.Trace(model, work, plan.Substations), plan.Steps, loads, taps);
        return limits.Converged && limits.Voltage >= Math.Min(MinVoltagePu, plan.MinVoltageAfter)
            && limits.Loading <= Math.Max(MaxLoadingPercent, plan.MaxLoadingAfter);
    }

    /// <summary>
    /// Orders the switching back to the normal state. Closings that need no interruption go first. Where
    /// supply must be broken to avoid a parallel, the crew is already in position before the break.
    /// A reserve stays closed while a ban keeps the normal supply open, so nobody loses voltage for good.
    /// </summary>
    /// <param name="switches">Switches out of their normal position that depend on each other. The rest has its own plan.</param>
    public static SwitchingPlan ReturnToNormal(GridModel model, PlanScope scope, IReadOnlyList<int> switches, bool[] closed, string?[] tags,
        BusLoads loads, int[] taps, int id, DateTime now)
    {
        var before = Topology.Trace(model, closed, scope.Substations);
        var buses = scope.Substations.Length == 0 ? [] : model.Buses.Where(b => before.IsLive(b.Index)).ToList();
        var kept = new HashSet<int>();
        while (true)
        {
            var plan = ReturnToNormal(model, switches, closed, tags, kept, id, now);
            if (Darkened(plan) == 0) return Finish(model, scope, plan, before, After(plan), loads, taps);
            // Never empty: without any opening nobody can lose supply.
            kept.Add(plan.Steps.Where(s => !s.Close).Select(s => s.Switch)
                .MinBy(sw => Darkened(ReturnToNormal(model, switches, closed, tags, [.. kept, sw], id, now))));
        }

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
    private static SwitchingPlan ReturnToNormal(GridModel model, IReadOnlyList<int> switches, bool[] closed, string?[] tags, HashSet<int> kept,
        int id, DateTime now)
    {
        var work = (bool[])closed.Clone();
        var steps = new List<PlanStep>();
        var none = new HashSet<int>();
        var pending = switches.Where(sw => tags[sw] is null && !kept.Contains(sw)).ToList();
        var skipped = switches.Count(sw => tags[sw] is not null);
        var crewInPosition = false;

        while (pending.Count > 0)
        {
            var closing = pending.Where(sw => !work[sw] && Interlock.Check(model, work, tags, none, sw, true) is null)
                .OrderByDescending(sw => model.Switches[sw].Remote).Cast<int?>().FirstOrDefault();
            if (closing is { } c)
            {
                Add(c, true, "Osnovno uklopno stanje", model.Switches[c].Remote ? RemoteDelay : crewInPosition ? CrewOnSite : CrewTravel);
                crewInPosition = false;
                continue;
            }

            var opening = pending.Where(sw => work[sw]).OrderByDescending(sw => model.Switches[sw].Remote)
                .Cast<int?>().FirstOrDefault();
            if (opening is not { } o) break; // only closings blocked by tagged switches remain

            work[o] = false;
            var crewNext = pending.Any(sw => !work[sw] && sw != o && !model.Switches[sw].Remote
                && Interlock.Check(model, work, tags, none, sw, true) is null);
            work[o] = true;
            Add(o, false, "Osnovno uklopno stanje", crewNext || !model.Switches[o].Remote ? CrewTravel : RemoteDelay);
            crewInPosition = crewNext;
        }

        var left = skipped + pending.Count + kept.Count;
        return new SwitchingPlan(id, PlanKind.ReturnToNormal, PlanStatus.Proposed, now, steps, 0, 0, 0, 0,
            left == 0 ? null : $"Van plana ostaje {left} aparata zbog zabrane manipulacije{(kept.Count > 0 ? ", jer bi inače deo potrošača ostao bez napona" : "")}.");

        void Add(int sw, bool close, string reason, TimeSpan delay)
        {
            work[sw] = close;
            pending.Remove(sw);
            steps.Add(new PlanStep(sw, close, reason, delay));
        }
    }
}
