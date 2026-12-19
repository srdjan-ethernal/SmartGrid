namespace SmartGrid.Core;

// Overload without a fault. The engine looks at the expected demand, warns hours before a limit is passed and proposes to
// move a part of the load to another feeder. A dispatcher always decides, because moving load interrupts somebody who has supply.
public sealed partial class GridEngine
{
    private static readonly TimeSpan LookInterval = TimeSpan.FromMinutes(15);
    /// <summary>How long a proposal that was dismissed, or that was not possible, is not made again.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromHours(4), RetryAfter = TimeSpan.FromHours(1);
    /// <summary>The normal state must have this much to spare for a whole day before load returns to it.</summary>
    private const double ReturnLoadingPercent = 90, ReturnVoltagePu = 0.93;

    private IReadOnlyList<ExpectedOverload> _ahead = [];
    private DateTime _nextLook;
    private bool _looking;
    /// <summary>A study of losses takes many processors, so the second one waits.</summary>
    private readonly Lock _oneStudy = new();
    /// <summary>By the node a plan would be made for, when it may be proposed again and why it is not now. Null when somebody has declined it.</summary>
    private readonly Dictionary<int, (DateTime Until, string? Reason)> _noRelief = [];

    /// <summary>Warn about expected overload and propose plans against it. Off by default, so that whoever calculates with an engine gets only what was asked for.</summary>
    public bool WatchLoad { get; set; }

    /// <param name="Moved">Load that was moved away and may return, see <see cref="SwitchingPlan.Core"/>.</param>
    private sealed record LookInput(bool[] Closed, int[]? Sources, PlanConditions Conditions, DemandOutlook Demand, DateTime Now, long Touch, List<(int Node, int[] Switches)> Moved);
    private sealed record LookResult(LookInput Input, IReadOnlyList<ExpectedOverload> Found, List<int> Returns);

    /// <summary>Soon after something has moved, otherwise now and then.</summary>
    private void LookSoon()
    {
        if (_now + TimeSpan.FromMinutes(1) is var soon && soon < _nextLook) _nextLook = soon;
    }

    private void WatchExpectedLoad()
    {
        if (!WatchLoad || _warmingUp || _looking || _retired || _now < _nextLook || _training is { Advice: false }) return;
        _nextLook = _now + LookInterval;
        var input = new LookInput((bool[])_closed.Clone(), _sources, Conditions(new BusLoads([], [])), Outlook(), _now, _touch,
            [.. Deviations().Where(d => d.Switches.TrueForAll(IsMovedByRelief)).Select(d => (CoreOf(d)[0], d.Switches.ToArray()))]);
        if (!PlansInBackground) { TakeLook(Look(input)); return; }
        _looking = true;
        _ = Task.Run(() =>
        {
            LookResult? result = null;
            try { result = Look(input); }
            catch (Exception) { } // tried again at the next look
            lock (_gate)
            {
                _looking = false;
                if (_retired || result is null) return;
                // Who supplies whom has changed in the meantime.
                if (_touch != input.Touch) { LookSoon(); return; }
                _revision++;
                TakeLook(result);
                UpdateAlarms();
                CalculatePlans();
                Snapshot = BuildSnapshot();
            }
            Publish();
        });
    }

    private bool IsMovedByRelief(int sw) => _movedBy[sw] is not 0 and var id && _plans.Find(p => p.Id == id) is { Kind: PlanKind.Relief };

    /// <summary>The load that this plan has moved is still where it was moved to.</summary>
    private bool IsReliefOpen(SwitchingPlan plan) => plan.Kind == PlanKind.Relief
        && plan.Steps.Any(s => _movedBy[s.Switch] == plan.Id && _closed[s.Switch] != Model.Switches[s.Switch].NormallyClosed);

    /// <summary>Uses nothing but its input, so it may run beside everything else.</summary>
    private LookResult Look(LookInput x)
    {
        var topology = Topology.Trace(Model, x.Closed, x.Sources);
        var found = LoadWatch.Find(Model, topology, x.Conditions with { Loads = x.Demand.Peak(x.Now, RestorationHorizon) }, x.Demand, x.Now, RestorationHorizon);
        var returns = new List<int>();
        if (x.Moved.Count > 0)
        {
            var day = x.Conditions with { Loads = x.Demand.Peak(x.Now, LongestForecast) };
            foreach (var (node, switches) in x.Moved)
            {
                var closed = (bool[])x.Closed.Clone();
                foreach (var sw in switches) closed[sw] = Model.Switches[sw].NormallyClosed;
                var after = Topology.Trace(Model, closed, x.Sources);
                int[] ends = [.. switches.SelectMany(Ends).Where(after.IsLive).Distinct()];
                var substations = ends.Select(n => after.NodeSubstation[n]).Distinct().ToArray();
                if (ends.Length == 0 || substations.Any(after.Loops.Contains)) continue;
                var state = new PlanLimits(Model, topology, day).After(after, substations, ends);
                if (state.Converged && state.Loading <= ReturnLoadingPercent && state.Voltage >= ReturnVoltagePu) returns.Add(node);
            }
        }
        return new(x, found, returns);
    }

    private void TakeLook(LookResult result)
    {
        _ahead = result.Found;
        var roots = _ahead.Select(r => r.Root).ToHashSet();
        foreach (var node in _noRelief.Where(n => n.Value.Until <= _now && !roots.Contains(n.Key)).Select(n => n.Key).ToList()) _noRelief.Remove(node);
        foreach (var plan in _plans.Where(p => p is { Kind: PlanKind.Relief, Status: PlanStatus.Proposed } && !roots.Contains(p.Core[0])).ToList())
        {
            EndPlan(plan, PlanStatus.Dismissed);
            Log(Flisr, L($"Rasterećenje više nije potrebno{At(plan)}, predlog je povučen"), Severity.Info);
        }
        foreach (var root in _ahead.Select(r => r.Root).Where(MayPropose)) Ask(PlanKind.Relief, root, execute: false);
        foreach (var node in result.Returns.Where(MayPropose)) Ask(PlanKind.ReturnToNormal, node, execute: false);
    }

    /// <summary>Nobody has declined it lately, and no other plan there waits for an answer or runs.</summary>
    private bool MayPropose(int node) => !(_noRelief.TryGetValue(node, out var no) && no.Until > _now)
        && !_requests.Any(r => r.Node == node) && !_plans.Any(p => p.IsActive && AreaOf(p).Contains(node));

    /// <summary>There is nowhere to move the load to. Said once, and tried again from time to time.</summary>
    private void NoRelief(int root, string reason)
    {
        if (!_noRelief.ContainsKey(root)) Log(Flisr, reason, Severity.Warning);
        _noRelief[root] = (_now + RetryAfter, reason);
    }

    private void Declined(SwitchingPlan plan)
    {
        if (plan.Kind == PlanKind.Relief || plan.Kind == PlanKind.ReturnToNormal && plan.Steps.Any(s => IsMovedByRelief(s.Switch)))
            _noRelief[plan.Core[0]] = (_now + Silence, null);
    }

    private void ExpectedAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        // What is past its limit already has an alarm of its own.
        foreach (var x in _ahead.Where(x => x.At > _now)) current[$"ahead:{x.Kind}:{x.Element}"] = (Severity.Warning, L($"Očekuje se {x.Text} oko {x.At:HH:mm}"));
    }

    private IReadOnlyList<ExpectedOverload> ExpectedNow() => [.. _ahead.Select(x => x with
    {
        Note = _noRelief.TryGetValue(x.Root, out var no) && no.Until > _now ? no.Reason ?? L($"Predlog je odbijen, novi stiže posle {no.Until:HH:mm}") : null,
    })];

    /// <summary>Asks again for a plan that was declined or not possible.</summary>
    public CommandResult RequestRelief(int root, string user) => Command(() =>
    {
        if (_training is { Advice: false }) return new(false, NoAdvice);
        if (_ahead.All(x => x.Root != root)) return new(false, L("Tu se u naredna 4 sata više ne očekuje prekoračenje"));
        if (_plans.Find(p => p.IsActive && AreaOf(p).Contains(root)) is { } plan)
            return new(false, plan.Status == PlanStatus.Executing ? PlanRunning + At(plan) : L("Predlog za taj deo mreže već čeka odluku"));
        _noRelief.Remove(root);
        Ask(PlanKind.Relief, root, execute: false);
        CalculatePlans();
        if (PlansInBackground) return new(true, L("Predlog se računa i stiže na stranu Mreža"));
        return _noRelief.TryGetValue(root, out var no) ? new(false, no.Reason!) : new(true, L("Predlog je spreman"));
    });

    /// <summary>What will be past its limits in the next hours if nothing is switched.</summary>
    public IReadOnlyList<ExpectedOverload> StudyExpectedLoad(TimeSpan horizon)
    {
        LookInput x;
        lock (_gate) x = new((bool[])_closed.Clone(), _sources, Conditions(new BusLoads([], [])), Outlook(), _now, _touch, []);
        return LoadWatch.Find(Model, Topology.Trace(Model, x.Closed, x.Sources), x.Conditions with { Loads = x.Demand.Peak(x.Now, horizon) }, x.Demand, x.Now, horizon);
    }

    /// <summary>Looks for other normally open points with lower losses. Nothing in the engine changes.</summary>
    public LossStudyResult StudyLosses(LossOptions options)
    {
        PlanConditions conditions;
        DemandOutlook demand;
        DateTime from;
        lock (_gate) (conditions, demand, from) = (Conditions(new BusLoads([], [])), Outlook(), _now.Date.AddDays(1));
        lock (_oneStudy) return LossStudy.Run(Model, conditions with { SupplyClosed = Model.Supply?.NormalState() }, demand, from, options);
    }
}
