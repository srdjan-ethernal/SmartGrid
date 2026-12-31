namespace SmartGrid.Core;

/// <summary>A plan that has to be calculated. Plain data, so it survives a restart.</summary>
/// <param name="Node">Any node of the part in question. What belongs to that part is found when the calculation starts.</param>
/// <param name="Execute">Start at once, if the automatic mode is still on by then.</param>
/// <param name="Waiting">Another running plan holds what this one needs. It is tried again when one of them ends.</param>
public sealed record PlanRequest(PlanKind Kind, int Node, bool Execute, bool Waiting = false);

// Switching plans. Every plan answers for one part of the network and holds the feeders it counts on for as long as
// it runs, so plans in different parts do not wait for each other. The calculation itself needs no lock.
public sealed partial class GridEngine
{
    private const int FinishedPlans = 10;
    /// <summary>How often a calculation may be overtaken by changes before it is done under the lock.</summary>
    private const int MaxAttempts = 3;
    private static string InLoop => L("Mreža je u petlji ili paralelnom radu, pa plan ne može da se izračuna");
    private static string Nothing => L("Nema potrebnih manipulacija");

    private readonly List<SwitchingPlan> _plans = [];
    private readonly List<PlanRequest> _requests = [];
    /// <summary>The running plan that counts on the node, 0 when there is none.</summary>
    private readonly int[] _holder;
    /// <summary>When something about the node that a plan depends on has changed last, as a number that only grows.</summary>
    private readonly long[] _touched;
    /// <summary>The plan that put the switch in its present position, 0 when it was something else.</summary>
    private readonly int[] _movedBy;
    private long _touch;
    private bool _planning;
    private Topology? _normal;

    /// <summary>Calculate plans beside the commands instead of inside them. Off by default, so that a result is there at once.</summary>
    public bool PlansInBackground { get; set; }

    /// <summary>Everything a calculation needs, taken at one moment.</summary>
    /// <param name="Closed">Positions once the running plans have finished.</param>
    /// <param name="Switches">Switches to return to normal, null when supply is being restored.</param>
    /// <param name="Planning">The network as the planner sees it: switches not commissioned yet are manual.</param>
    private sealed record PlanInput(PlanKind Kind, int Id, int[] Core, IReadOnlyList<int>? Switches, bool[] Closed, string?[] Bans,
        HashSet<int> FaultNodes, PlanConditions Conditions, int[] Holder, DateTime Now, long Touch, int[]? Sources, GridModel Planning,
        ProductionInput Production)
    {
        public required Topology Normal { get; init; }
        /// <summary>Batteries that may supply as an island what the plan leaves without supply, with what an island needs to know.</summary>
        public IReadOnlyList<IslandSource> Islands { get; init; } = [];
        public double[] Demand { get; init; } = [];
        public double[] Solar { get; init; } = [];
    }

    /// <param name="Plan">Null when the surroundings are in a loop.</param>
    private sealed record PlanResult(PlanInput Input, PlanScope Scope, Topology Topology, PlanLimits Limits, SwitchingPlan? Plan);

    /// <summary>Switches out of their normal position that depend on each other, with all the feeders concerned.</summary>
    /// <param name="Plans">Plans that moved them. Load that one plan has shifted to make room for another part must not come back first.</param>
    private sealed record Deviation(List<int> Switches, HashSet<int> Feeders, HashSet<int> Plans);

    // ---- what is held by whom ------------------------------------------------------------------

    private int[] Ends(int sw) => [Model.Switches[sw].Bus, Model.BranchNode(Model.Switches[sw].Branch)];

    private void Touch(IEnumerable<int> nodes)
    {
        _touch++;
        foreach (var node in nodes) _touched[node] = _touch;
    }

    private SwitchingPlan? Running(int id) => id == 0 ? null : _plans.Find(p => p.Id == id && p.Status == PlanStatus.Executing);

    /// <summary>The running plan that must not be disturbed at any of these nodes.</summary>
    private SwitchingPlan? RunningAt(IEnumerable<int> nodes) => Running(nodes.Select(n => _holder[n]).FirstOrDefault(id => id != 0));

    private static string At(SwitchingPlan plan) => plan.Place.Length == 0 ? "" : $" ({plan.Place})";

    private void StorePlan(SwitchingPlan plan)
    {
        var i = _plans.FindIndex(p => p.Id == plan.Id);
        if (i < 0) _plans.Add(plan); else _plans[i] = plan;
        // The plan of a job that still goes on says what its end has to bring back.
        while (_plans.Count(p => !p.IsActive && !IsOpen(p)) > FinishedPlans) _plans.RemoveAt(_plans.FindIndex(p => !p.IsActive && !IsOpen(p)));
        bool IsOpen(SwitchingPlan p) => IsWorkOpen(p) || IsReliefOpen(p);
    }

    private IEnumerable<int> AreaOf(SwitchingPlan plan) => plan.Area ?? Enumerable.Range(0, Model.NodeCount);

    private void Hold(SwitchingPlan plan)
    {
        foreach (var node in AreaOf(plan)) _holder[node] = plan.Id;
        Touch(AreaOf(plan));
    }

    /// <summary>Frees what the plan has held. Whoever waits may try again with the next <see cref="CalculatePlans"/>.</summary>
    private void EndPlan(SwitchingPlan plan, PlanStatus status)
    {
        StorePlan(plan with { Status = status });
        if (plan.Status != PlanStatus.Executing) return;
        foreach (var node in AreaOf(plan))
            if (_holder[node] == plan.Id) _holder[node] = 0;
        Touch(AreaOf(plan));
        // Somebody, or something, did not want this plan. Only others may continue by themselves.
        if (status != PlanStatus.Completed) Forget(plan.Core);
        for (var i = 0; i < _requests.Count; i++) _requests[i] = _requests[i] with { Waiting = false };
    }

    private void Forget(IEnumerable<int> nodes)
    {
        var about = nodes.ToHashSet();
        _requests.RemoveAll(r => about.Contains(r.Node));
    }

    private void LoadPlans(EngineState state)
    {
        foreach (var plan in state.AllPlans)
        {
            // A proposal of an older version does not say what it counts on. It is quickly asked for again.
            var usable = plan.Area is not null || plan.Status != PlanStatus.Proposed;
            _plans.Add(usable ? plan : plan with { Status = PlanStatus.Dismissed });
            if (plan.Status == PlanStatus.Executing) Hold(plan);
        }
        _requests.AddRange(state.PlanRequests ?? []);
    }

    /// <summary>Withdraws proposals that answer for any of these nodes.</summary>
    private void DismissProposals(IReadOnlySet<int> nodes)
    {
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Proposed && p.Core.Any(nodes.Contains)).ToList())
            EndPlan(plan, PlanStatus.Dismissed);
    }

    /// <summary>The network has changed under the plans that count on these nodes, whether they wait or run.</summary>
    /// <returns>The plans as they were.</returns>
    private List<SwitchingPlan> DropPlans(IEnumerable<int> nodes, string reason)
    {
        var changed = nodes.ToHashSet();
        var dropped = _plans.Where(p => p.IsActive && AreaOf(p).Any(changed.Contains)).ToList();
        foreach (var plan in dropped)
        {
            var executing = plan.Status == PlanStatus.Executing;
            EndPlan(plan, executing ? PlanStatus.Aborted : PlanStatus.Dismissed);
            if (executing) Log(Flisr, L($"Plan prekinut{At(plan)}: {reason}"), Severity.Critical);
        }
        return dropped;
    }

    /// <summary>Plans that counted on the suspected part are gone, and the other faults they dealt with need new ones.</summary>
    /// <param name="left">Nodes that were suspected until now.</param>
    private void PlanAfterFault(Fault fault, string reason, bool execute, IEnumerable<int>? left = null)
    {
        var touched = Topology.Flood(Model, _closed, fault.Nodes.Where(n => !_topology.IsLive(n)));
        touched.UnionWith(fault.Nodes);
        if (left is not null) touched.UnionWith(left);
        DropPlans(touched, reason);
        Ask(PlanKind.Restoration, fault, execute);
        // With equipment, the trip itself has already stopped the plans that counted on this feeder.
        foreach (var plan in _plans.Where(p => p is { Kind: not (PlanKind.ReturnToNormal or PlanKind.Relief), Status: PlanStatus.Aborted or PlanStatus.Dismissed }
            && AreaOf(p).Any(touched.Contains)).ToList())
            foreach (var other in _faults.Where(f => f.Id != fault.Id && f.Nodes.Overlaps(plan.Core)
                && !_plans.Any(p => p.IsActive && f.Nodes.Overlaps(p.Core))).ToList())
                Ask(plan.Kind, other, execute && plan is { Status: PlanStatus.Aborted, Kind: PlanKind.Restoration });
        CalculatePlans();
    }

    /// <summary>Call after the fault has been removed from the list.</summary>
    private void PlanAfterRepair(Fault fault)
    {
        Touch(fault.Nodes);
        Forget(fault.Nodes);
        var (feeders, others) = (fault.Nodes.SelectMany(FeedersOf).ToHashSet(), FaultNodes());
        // Not everything here can return to normal while another fault is still waiting on the same feeders.
        var shared = Deviations().Any(d => d.Feeders.Overlaps(feeders) && HasFault(d, others));
        Ask(shared ? PlanKind.ManualRestoration : PlanKind.ReturnToNormal, fault.Nodes.Min(), execute: false);
        CalculatePlans();
    }

    // ---- which part ------------------------------------------------------------------------------

    /// <summary>The part without supply around the node, as far as no running plan deals with it.</summary>
    private HashSet<int> DeadPart(int seed)
    {
        var part = new HashSet<int>();
        Fill([seed]);
        // An earlier plan may have left a piece of the same feeder without supply behind a piece that has it again.
        _normal ??= Topology.Trace(Model, Model.NormalState());
        var feeders = part.Select(n => _normal.NodeFeeder[n]).Where(f => f >= 0).ToHashSet();
        Fill([.. Enumerable.Range(0, Model.NodeCount).Where(n => feeders.Contains(_normal.NodeFeeder[n]))]);
        return part;

        void Fill(IEnumerable<int> seeds)
        {
            var next = new Stack<int>(seeds);
            while (next.TryPop(out var node))
            {
                if (_topology.IsLive(node) || _holder[node] != 0 || !part.Add(node)) continue;
                foreach (var sw in Model.SwitchesAt(node)) next.Push(Model.OtherNode(sw, node));
            }
        }
    }

    /// <summary>The feeder that usually supplies the node and the one that does now.</summary>
    private IEnumerable<int> FeedersOf(int node)
    {
        _normal ??= Topology.Trace(Model, Model.NormalState());
        if (_normal.NodeFeeder[node] is >= 0 and var usual) yield return usual;
        if (_topology.NodeFeeder[node] is >= 0 and var present) yield return present;
    }

    private List<Deviation> Deviations()
    {
        var result = new List<Deviation>();
        foreach (var s in Model.Switches)
        {
            if (_closed[s.Index] == s.NormallyClosed) continue;
            var merged = new Deviation([s.Index], Ends(s.Index).SelectMany(FeedersOf).ToHashSet(), _movedBy[s.Index] == 0 ? [] : [_movedBy[s.Index]]);
            foreach (var d in result.Where(d => d.Feeders.Overlaps(merged.Feeders) || d.Plans.Overlaps(merged.Plans)).ToList())
            {
                result.Remove(d);
                merged.Switches.AddRange(d.Switches);
                merged.Feeders.UnionWith(d.Feeders);
                merged.Plans.UnionWith(d.Plans);
            }
            merged.Switches.Sort();
            result.Add(merged);
        }
        return [.. result.OrderBy(d => d.Switches[0])];
    }

    private bool HasFault(Deviation d, HashSet<int> faultNodes) => faultNodes.SelectMany(FeedersOf).Any(d.Feeders.Contains);

    private int[] CoreOf(Deviation d) => [.. d.Switches.SelectMany(Ends).Distinct().Order()];

    /// <param name="held">A running plan has to end first.</param>
    /// <returns>Null also when there is nothing to plan there.</returns>
    private PlanInput? Prepare(PlanKind kind, int node, out bool held)
    {
        held = false;
        var faultNodes = FaultNodes();
        int[] core;
        List<int>? switches = null;
        if (kind == PlanKind.ReturnToNormal)
        {
            var near = FeedersOf(node).ToList();
            if (Deviations().Find(d => near.Any(d.Feeders.Contains) || d.Switches.SelectMany(Ends).Contains(node)) is not { } deviation) return null;
            if (HasFault(deviation, faultNodes) || WorkIn(deviation) is not null) return null;
            (switches, core) = (deviation.Switches, CoreOf(deviation));
        }
        else if (kind == PlanKind.Relief)
        {
            if (!_topology.IsLive(node)) return null;
            core = [node];
        }
        else
        {
            var part = DeadPart(node);
            // A suspected section is isolated as a whole, even if a piece of it has voltage.
            foreach (var f in _faults.Where(f => f.Nodes.Contains(node) || f.Nodes.Overlaps(part)).ToList()) part.UnionWith(f.Nodes);
            held = _holder[node] != 0;
            core = [.. part.Order()];
        }
        held |= core.Any(n => _holder[n] != 0);
        if (held || core.Length == 0) return null;

        var closed = (bool[])_closed.Clone();
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Executing))
            foreach (var step in plan.Steps.Where(s => s.Status == StepStatus.Pending)) closed[step.Switch] = step.Close;
        return new PlanInput(kind, _nextId++, core, switches, closed, (string?[])PlannerBans().Clone(), faultNodes, Conditions(),
            (int[])_holder.Clone(), _now, _touch, _sources, _plannerModel, Production(_now, RestorationHorizon))
        {
            Normal = _normal ??= Topology.Trace(Model, Model.NormalState()),
            Islands = kind is PlanKind.Restoration or PlanKind.ManualRestoration ? FreeIslandSources() : [],
            Demand = kind is PlanKind.Restoration or PlanKind.ManualRestoration && _islandSources.Count > 0 ? (double[])_demand.Clone() : [],
            Solar = kind is PlanKind.Restoration or PlanKind.ManualRestoration && _islandSources.Count > 0 ? SolarNow() : [],
        };
    }

    /// <summary>Uses nothing but its input, so it may run beside everything else.</summary>
    /// <param name="quick">Does not look for load to move as long as usual. For use under the lock.</param>
    private PlanResult Calculate(PlanInput x, bool quick = false)
    {
        var topology = Topology.Trace(Model, x.Closed, x.Sources);
        bool Locked(int node) => x.Holder[node] != 0;
        var scope = PlanScope.Around(Model, topology, x.Core, Locked);
        var limits = new PlanLimits(Model, topology, x.Conditions);
        if (scope.Substations.Any(topology.Loops.Contains)) return new(x, scope, topology, limits, null);
        var plan = x.Switches is { } switches
            ? SwitchingPlanner.ReturnToNormal(x.Planning, scope, switches, x.Closed, x.Bans, limits, x.Id, x.Now) : Search(scope);
        if (x.Kind == PlanKind.ReturnToNormal && plan.MaxLoadingAfter > SwitchingPlanner.MaxLoadingPercent)
            plan = plan with { Note = L($"{plan.Note} Posle povratka se očekuje opterećenje iznad 100%.").Trim() };
        // Only when it is needed: the wider the surroundings, the more there is that may change in the meantime.
        if (plan.Limited && !quick && PlanScope.Around(Model, topology, x.Core, Locked, rings: 2) is var wide && wide.Substations.Length > scope.Substations.Length
            && !wide.Substations.Any(topology.Loops.Contains) && Search(wide) is var other && (other.CustomersOutAfter < plan.CustomersOutAfter || x.Kind == PlanKind.Relief && !other.Limited)) (scope, plan) = (wide, other);
        return new(x, scope, topology, limits, WithIsland(x, WithAllowance(WithBasis(Model,
            WithProtection(Model, WithProduction(Model, plan, x.Closed, x.Conditions, x.Production), x.Closed, limits), x.Production.Demand, x.Normal), x.Conditions)) with { Place = PlaceOf(plan), Options = PlanOptions.Find(x.Planning, scope, plan, x.Closed, x.Bans, x.FaultNodes, limits) });

        SwitchingPlan Search(PlanScope around) => (quick ? SwitchingPlanner.QuickSearch : SwitchingPlanner.ThoroughSearch) is var most && x.Kind == PlanKind.Relief
            ? SwitchingPlanner.Relieve(x.Planning, around, x.Closed, x.Bans, x.FaultNodes, limits, x.Id, x.Now, most)
            : SwitchingPlanner.Restore(x.Planning, around, x.Closed, x.Bans, x.FaultNodes, limits, x.Kind == PlanKind.ManualRestoration, x.Id, x.Now, most);
    }

    /// <summary>Loads, voltages and the supply network as a plan made now has to reckon with them.</summary>
    /// <param name="horizon">How long the plan is to last, null for a restoration.</param>
    private PlanConditions Conditions(TimeSpan? horizon = null) => Conditions(Outlook().Peak(_now, horizon ?? RestorationHorizon));

    private PlanConditions Conditions(BusLoads loads) => new(loads, (int[])_taps.Clone(), (bool[])_tapManual.Clone(), VoltageTargets(),
        Model.Supply is null ? null : (bool[])_supplyClosed.Clone(), Model.Supply is null ? null : (int[])_supplyTaps.Clone()) { TransformerAllowed = TransformerAllowed() };

    /// <summary>
    /// A part without supply belongs to no feeder at the moment, and the plan alone knows only its reserves.
    /// People look for the feeder that has failed, so that one comes first.
    /// </summary>
    private string PlaceOf(SwitchingPlan plan)
    {
        var normal = _normal ??= Topology.Trace(Model, Model.NormalState());
        var own = plan.Core.Select(n => normal.NodeFeeder[n]).Where(f => f >= 0).Distinct().Order().Select(f => Model.Feeders[f].Id);
        return string.Join(", ", own.Concat(plan.Place.Split(", ", StringSplitOptions.RemoveEmptyEntries)).Distinct());
    }

    /// <summary>Something that the calculation counted on has changed in the meantime.</summary>
    private bool IsStale(PlanResult result)
    {
        if (_touch == result.Input.Touch) return false;
        var (core, substations) = (result.Scope.Core.ToHashSet(), result.Scope.Substations.ToHashSet());
        for (var node = 0; node < _touched.Length; node++)
            if (_touched[node] > result.Input.Touch && (core.Contains(node) || substations.Contains(result.Topology.NodeSubstation[node]))) return true;
        return false;
    }

    // ---- calculation -----------------------------------------------------------------------------

    private void Ask(PlanKind kind, Fault fault, bool execute)
    {
        Forget(fault.Nodes);
        Ask(kind, fault.Nodes.Min(), execute);
    }

    private void Ask(PlanKind kind, int node, bool execute)
    {
        if (_training is { Advice: false }) return;
        _requests.RemoveAll(r => r.Node == node);
        _requests.Add(new PlanRequest(kind, node, execute));
    }

    /// <summary>Calculates everything asked for, at once or beside the commands.</summary>
    private void CalculatePlans()
    {
        if (PlansInBackground)
        {
            if (_planning || _retired || _requests.All(r => r.Waiting)) return;
            _planning = true;
            _ = Task.Run(CalculateInBackground);
            return;
        }
        while (NextInput() is (var request, var input)) Take(request, Calculate(input));
    }

    private (PlanRequest Request, PlanInput Input)? NextInput()
    {
        while (_requests.FindIndex(r => !r.Waiting) is >= 0 and var i)
        {
            var request = _requests[i];
            if (Prepare(request.Kind, request.Node, out var held) is { } input) return (request, input);
            if (held) _requests[i] = request with { Waiting = true };
            else _requests.RemoveAt(i);
        }
        return null;
    }

    private void CalculateInBackground()
    {
        for (var attempts = 0; ;)
        {
            PlanRequest request;
            PlanInput input;
            lock (_gate)
            {
                if (_retired || NextInput() is not (var r, var x))
                {
                    _planning = false;
                    if (_retired || Snapshot.PlansPending == 0) return;
                    // The last ones asked for turned out to need no plan.
                    Snapshot = BuildSnapshot();
                    break;
                }
                (request, input) = (r, x);
            }
            PlanResult? result = null;
            if (attempts < MaxAttempts)
            {
                try { result = Calculate(input); }
                catch (Exception) { attempts = MaxAttempts; } // repeated below, where a failure is reported
            }
            lock (_gate)
            {
                if (_retired) { _planning = false; return; }
                // Asked differently in the meantime, or not needed any more.
                if (!_requests.Contains(request)) { attempts = 0; continue; }
                if (result is not null && IsStale(result)) { attempts++; continue; }
                _revision++;
                if (result is not null) Take(request, result); else TakeNow(request);
                attempts = 0;
                UpdateAlarms();
                Snapshot = BuildSnapshot();
            }
            Publish();
        }
        Publish();
    }

    /// <summary>The calculation under the lock. One that fails must not take the others with it.</summary>
    private void TakeNow(PlanRequest request)
    {
        try
        {
            if (Prepare(request.Kind, request.Node, out _) is { } input) Take(request, Calculate(input, quick: true));
        }
        catch (Exception ex)
        {
            _requests.Remove(request);
            Log(Flisr, L($"Plan nije mogao da se izračuna: {ex.Message}"), Severity.Critical);
        }
    }

    private void Take(PlanRequest request, PlanResult result)
    {
        var core = result.Scope.Core.ToHashSet();
        // One plan answers for everybody who asked about the same part.
        _requests.RemoveAll(r => r == request || core.Contains(r.Node));
        if (result.Plan is not { } plan)
        {
            Log(Flisr, InLoop, Severity.Warning);
            return;
        }
        DismissProposals(core);
        // What another plan holds now may be free when it ends.
        if (plan.Blocked) _requests.Add(request with { Waiting = true });
        if (plan.Steps.Count == 0 && plan.Kind == PlanKind.Relief)
        {
            if (plan.Note is { } reason) NoRelief(plan.Core[0], reason);
            return;
        }
        if (plan.Steps.Count == 0)
        {
            Log(Flisr, plan.Note ?? L("Nema manipulacija koje bi poboljšale stanje"), Severity.Info);
            return;
        }
        StorePlan(plan);
        if (plan.Kind == PlanKind.Relief) Log(Flisr, L($"Predlog rasterećenja{At(plan)}: {plan.Steps.Count} manipulacija, najveće opterećenje posle toga {plan.MaxLoadingAfter:0}%"), Severity.Info);
        else Log(Flisr, L($"Plan sa {plan.Steps.Count} manipulacija{At(plan)}, bez napona {plan.CustomersOutBefore} → {plan.CustomersOutAfter} potrošača"), Severity.Info);
        var clear = _faults.Where(f => f.Nodes.Overlaps(core)).All(f => f.Clear);
        if (!request.Execute || !clear || !_auto || _field is { Control: false }) return;
        if (CannotStart(plan) is null) Execute(plan);
        else if (!plan.Blocked) _requests.Add(request with { Waiting = true });
    }

    /// <summary>Why other running plans do not let this one begin.</summary>
    private string? CannotStart(SwitchingPlan plan)
    {
        if (RunningAt(AreaOf(plan)) is { } other) return PlanRunning + At(other);
        return _plans.All(p => p.Status != PlanStatus.Executing) || SwitchingPlanner.FitsNow(Model, _closed, new PlanLimits(Model, _topology, Conditions()), plan) ? null
            : L("Ovaj plan računa na rasterećenje koje drugi plan još nije izvršio. Sačekaj njegov kraj.");
    }

    // ---- operator --------------------------------------------------------------------------------

    public CommandResult ApprovePlan(int id, string user) => Command(() =>
    {
        if (_plans.Find(p => p.Id == id) is not { Status: PlanStatus.Proposed, Area: not null } plan)
            return new CommandResult(false, L("Predlog više nije važeći"));
        if (RunningAt(plan.Core) is { } other) return new CommandResult(false, PlanRunning + At(other));
        if (_field is { } field)
        {
            if (!field.Control && plan.Steps.Any(s => Commandable(s.Switch))) return new CommandResult(false, ControlOff);
            if (plan.Steps.Count > 0 && Obstacle(plan.Steps[0].Switch) is { } obstacle) return new CommandResult(false, obstacle);
        }
        if (plan.Kind == PlanKind.Isolation) return ApproveIsolation(plan, user);
        // Conditions may have moved since the proposal was made. Run exactly what the operator saw, or ask again.
        var seed = plan.Kind == PlanKind.ReturnToNormal ? plan.Core[0]
            : plan.Core.FirstOrDefault(n => _faults.Any(f => f.Nodes.Contains(n)), plan.Core[0]);
        var input = Prepare(plan.Kind, seed, out _);
        var result = input is null ? null : Calculate(input, quick: true);
        if (result is { Plan: null }) return new CommandResult(false, InLoop);
        if (result is { Plan: { } now, Input: var x }
            && SwitchingPlanner.StillValid(Model, result.Scope, x.Closed, x.Bans, x.FaultNodes, result.Limits, plan, now))
        {
            if (CannotStart(plan) is { } reason) return new CommandResult(false, reason);
            Log(user, L($"Plan manipulacija odobren{At(plan)}"), Severity.Info);
            // The sun has moved since the proposal was made. The switching stays what the operator saw.
            Execute(plan with { Production = now.Production, Protection = now.Protection });
            return new CommandResult(true, L("Plan se izvršava"));
        }
        if (PlansInBackground && input is not null)
        {
            _plans.Remove(plan);
            Ask(plan.Kind, seed, execute: false);
            Log(Flisr, L($"Stanje mreže se promenilo, predlog se ponovo računa{At(plan)}"), Severity.Warning);
            CalculatePlans();
            return new CommandResult(false, L("Stanje mreže se promenilo. Novi predlog se računa."));
        }
        result = input is null ? null : Calculate(input);
        if (result?.Plan is not { Steps.Count: > 0 } fresh)
        {
            EndPlan(plan, PlanStatus.Dismissed);
            Log(Flisr, L("Stanje mreže se promenilo, predlog je povučen"), Severity.Warning);
            return new CommandResult(false, L($"Stanje mreže se promenilo, pa je predlog povučen. {result?.Plan?.Note}").Trim());
        }
        _plans.Remove(plan);
        DismissProposals(fresh.Core.ToHashSet());
        StorePlan(fresh);
        Log(Flisr, L($"Stanje mreže se promenilo, predlog je ponovo izračunat{At(fresh)}"), Severity.Warning);
        return new CommandResult(false, L("Stanje mreže se promenilo. Proverite novi predlog."));
    });

    public CommandResult DismissPlan(int id, string user) => Command(() =>
    {
        if (_plans.Find(p => p.Id == id) is not { IsActive: true } plan) return new CommandResult(false, L("Plan više nije aktivan"));
        var executing = plan.Status == PlanStatus.Executing;
        Forget(plan.Core);
        Declined(plan);
        EndPlan(plan, executing ? PlanStatus.Aborted : PlanStatus.Dismissed);
        Log(user, (executing ? L("Izvršavanje plana prekinuto") : L("Predlog odbijen")) + At(plan), Severity.Warning);
        CalculatePlans();
        return new CommandResult(true, L("Plan je zatvoren"));
    });

    /// <summary>Builds new proposals for the present state, one for every independent part of the network.</summary>
    public CommandResult RequestPlan(PlanKind kind, string user) => Command(() =>
    {
        if (_training is { Advice: false }) return new CommandResult(false, NoAdvice);
        var (places, refusal) = PlacesFor(kind);
        if (places.Count == 0) return new CommandResult(false, refusal);
        if (places.Count > 1)
        {
            foreach (var place in places) Ask(place.Kind, place.Node, execute: false);
            Log(user, L($"Zatraženi predlozi planova manipulacija: {places.Count}"), Severity.Info);
            CalculatePlans();
            return new CommandResult(true, PlansInBackground ? L($"Računa se {places.Count} predloga") : L("Predlozi su spremni"));
        }

        if (Prepare(places[0].Kind, places[0].Node, out _) is not { } input) return new CommandResult(false, refusal);
        if (Calculate(input, quick: PlansInBackground).Plan is not { } plan) return new CommandResult(false, InLoop);
        if (PlansInBackground && plan.Limited)
        {
            Ask(places[0].Kind, places[0].Node, execute: false);
            CalculatePlans();
            return new CommandResult(true, L("Traži se rešenje sa prebacivanjem opterećenja. Predlog stiže za nekoliko sekundi."));
        }
        if (plan.Steps.Count == 0) return new CommandResult(false, plan.Note ?? Nothing);
        Forget(plan.Core);
        DismissProposals(plan.Core.ToHashSet());
        StorePlan(plan);
        Log(user, L($"Zatražen predlog plana manipulacija{At(plan)}"), Severity.Info);
        return new CommandResult(true, L("Predlog je spreman"));
    });

    /// <summary>One node for every part that needs its own plan, or the reason why there is none.</summary>
    private (List<(PlanKind Kind, int Node)> Places, string Refusal) PlacesFor(PlanKind kind)
    {
        var places = new List<(PlanKind, int)>();
        string? refusal = null;
        var undecided = Undecided();
        string Wait(int breaker) => L($"Još se ne zna da li je ispad {Model.Switches[breaker].Id} trajan kvar");
        if (kind == PlanKind.ReturnToNormal)
        {
            var faultNodes = FaultNodes();
            foreach (var d in Deviations())
            {
                if (undecided.Where(sw => Ends(sw).SelectMany(FeedersOf).Any(d.Feeders.Contains)).ToList() is [var tripped, ..]) refusal ??= Wait(tripped);
                else if (HasFault(d, faultNodes)) refusal ??= L("Kvar još nije otklonjen");
                else if (RunningAt(CoreOf(d)) is { } other) refusal ??= PlanRunning + At(other);
                else if (WorkIn(d) is { } order) refusal ??= L($"Rad po nalogu {order} još traje. Povratak se predlaže kada se ukinu njegove zabrane.");
                else places.Add((kind, CoreOf(d)[0]));
            }
            return (places, refusal ?? Nothing);
        }

        var seen = new HashSet<int>();
        foreach (var f in _faults.Where(f => !seen.Overlaps(f.Nodes)))
        {
            if (RunningAt(f.Nodes) is { } other) { refusal ??= PlanRunning + At(other); continue; }
            var part = DeadPart(f.Nodes.Min());
            part.UnionWith(f.Nodes);
            seen.UnionWith(part);
            if (undecided.Where(sw => Ends(sw).Any(part.Contains)).ToList() is [var tripped, ..]) { refusal ??= Wait(tripped); continue; }
            // Once the place of a fault is known, only a crew can narrow the section down.
            var located = _faults.Any(x => x.Located && part.Overlaps(x.Nodes));
            places.Add((located ? PlanKind.ManualRestoration : kind, f.Nodes.Min()));
        }
        return (places, refusal ?? (undecided is [var first, ..] ? Wait(first) : L("Nema aktivnog kvara")));
    }

    // ---- execution -------------------------------------------------------------------------------

    private void Execute(SwitchingPlan plan)
    {
        plan = plan with { Status = PlanStatus.Executing };
        StorePlan(plan);
        Hold(plan);
        LimitFor(plan);
        ScheduleStep(plan, 0);
    }

    private void ScheduleStep(SwitchingPlan plan, int index) =>
        Schedule(IsLive ? TimeSpan.Zero : plan.Steps[index].Delay, TaskKind.PlanStep, plan.Id, index);

    private void RunPlanStep(int planId, int index, bool crewReady = false)
    {
        if (Running(planId) is not { } plan) return;
        var step = plan.Steps[index];
        if (Interlock.Check(Model, _closed, _tags, FaultNodes(), step.Switch, step.Close, _available) is { } reason)
        {
            StopPlan(planId, index, reason);
            return;
        }
        if (IsLive) { StartLiveStep(plan, index, crewReady); return; }
        if (DriveFails(step.Switch)) return;
        SetSwitch(step.Switch, step.Close);
        CompleteStep(planId, index);
    }

    private void CompleteStep(int planId, int index)
    {
        if (Running(planId) is not { } plan) return;
        var step = plan.Steps[index];
        var steps = plan.Steps.ToArray();
        steps[index] = step with { Status = StepStatus.Done, DoneAt = _now };
        plan = plan with { Steps = steps };
        StorePlan(plan);
        _movedBy[step.Switch] = plan.Id;
        Log(Flisr, L($"{Model.Switches[step.Switch].Id} {(step.Close ? L("uključen") : L("isključen"))} ({step.Reason.ToLowerInvariant()})"), Severity.Info);
        TryStartRepairs();
        if (index < steps.Length - 1) { ScheduleStep(plan, index + 1); return; }

        EndPlan(plan, PlanStatus.Completed);
        var area = AreaOf(plan).ToHashSet();
        var dark = area.Where(n => !Model.IsBranchNode(n) && !_topology.IsLive(n)).Sum(n => Model.Buses[n].Customers);
        Log(Flisr, L($"Plan završen{At(plan)}, bez napona {dark} potrošača"), Severity.Info);
        // Something may have been located or repaired while this plan was running.
        var here = _faults.Where(f => f.Nodes.Overlaps(area)).ToList();
        foreach (var f in here.Where(f => f.Stage == FaultStage.Located)) Ask(PlanKind.ManualRestoration, f, execute: false);
        if (plan.Kind == PlanKind.Isolation) SecureWork(plan);
        if (plan.Kind == PlanKind.ReturnToNormal) ReleasePlants();
        if (here.Count == 0 && plan.Kind is not (PlanKind.ReturnToNormal or PlanKind.Isolation or PlanKind.Relief))
            foreach (var d in Deviations().Where(d => d.Switches.SelectMany(Ends).Any(area.Contains)))
                Ask(PlanKind.ReturnToNormal, CoreOf(d)[0], execute: false);
        CalculatePlans();
    }

    private void StopPlan(int planId, int step, string reason)
    {
        if (Running(planId) is not { } plan) return;
        var steps = plan.Steps.ToArray();
        steps[step] = steps[step] with { Status = StepStatus.Failed };
        EndPlan(plan with { Steps = steps }, PlanStatus.Aborted);
        Log(Flisr, L($"Plan prekinut{At(plan)}: {reason}"), Severity.Critical);
        CalculatePlans();
    }
}
