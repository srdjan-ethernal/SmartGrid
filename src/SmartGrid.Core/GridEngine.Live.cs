namespace SmartGrid.Core;

// Work with equipment. The engine never assumes that something happened in the field: positions change only
// when the equipment or a person reports them, and a plan waits for that report before its next step.
public sealed partial class GridEngine
{
    private static readonly TimeSpan TripWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IndicatorWindow = TimeSpan.FromSeconds(60);
    // Connecting takes a moment. Alarms that only say so would teach people to ignore them.
    private static readonly TimeSpan LinkGrace = TimeSpan.FromSeconds(5), PositionGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UnknownRetry = TimeSpan.FromSeconds(5);
    private const string Protection = "Zaštita";
    private const string Field = "Oprema";
    private static string ControlOff => L("Upravljanje opremom je isključeno");
    public static string ReadOnlyRefusal => L("Probni rad: sistem samo prati opremu i ne može da upravlja njome. Upravljanje se omogućava u podešavanjima servera, posle prijema.");
    private static string PlanRunning => L("Plan manipulacija je u toku");

    private sealed class FieldState(GridModel model, LiveSetup setup)
    {
        public readonly LiveSetup Setup = setup;
        public readonly PositionQuality[] Positions = [.. setup.Telemetered.Select(t => t ? PositionQuality.Unknown : PositionQuality.Entered)];
        // By number of the switch, section, feeder or busbar. Those of the supply network come after the others.
        public readonly DateTime?[] OpenedAt = new DateTime?[model.SwitchCount];
        public readonly DateTime?[] TripAt = new DateTime?[model.SwitchCount];
        public readonly bool?[] Trip = new bool?[model.SwitchCount];
        public readonly bool?[] Indicator = new bool?[model.SwitchCount];
        /// <summary>Last trusted state. A signal that was on before the link was lost is not a new event when the link returns.</summary>
        public readonly bool[] TripSeen = new bool[model.SwitchCount], IndicatorSeen = new bool[model.SwitchCount];
        public readonly DateTime?[] IndicatorAt = new DateTime?[model.SwitchCount];
        /// <summary>The present opening of the breaker is already dealt with, so a trip signal that stays on means nothing new.</summary>
        public readonly bool[] TripHandled = new bool[model.SwitchCount];
        public readonly bool[] Unconfirmed = new bool[model.SwitchCount];
        /// <summary>Switches of the supply network that the protection has opened, by their index there.</summary>
        public readonly HashSet<int> SupplyTrips = [];
        public readonly double?[] CurrentA = new double?[model.Branches.Count + (model.Supply?.Elements.Count ?? 0)];
        public readonly double?[] FeederKw = new double?[model.Feeders.Count + (model.Supply?.Elements.Count ?? 0)];
        public readonly double?[] BusKv = new double?[model.Buses.Count + (model.Supply?.Buses.Count ?? 0)];
        /// <summary>Per substation, since when the measured voltage does not agree with the positions.</summary>
        public readonly DateTime?[] DoubtSince = new DateTime?[model.Substations.Count];
        public readonly double?[] PlantKw = new double?[model.Plants.Count];
        /// <summary>Correction of the expected demand so that the calculation agrees with the measurements.</summary>
        public double[] LoadScale = [.. Enumerable.Repeat(1.0, model.Buses.Count)];
        public readonly List<PendingCommand> Pending = [];
        public readonly Dictionary<int, bool[]> BeforeFault = [];
        public readonly List<PendingCommand> Outbox = [];
        public readonly Dictionary<int, string> Failures = [];
        public IReadOnlyList<LinkState> Links = [];
        public DateTime? UnknownSince;
        public bool Control;
        public bool RefreshWanted;
    }

    private readonly FieldState? _field;
    private Rollout? _rollout;
    /// <summary>The model the planner works with. With a rollout, switches not commissioned yet are manual in it.</summary>
    private GridModel _plannerModel;
    private readonly Dictionary<int, CommissioningTest> _tests = [];

    public static string NotCommissioned => L("Aparat još nije pušten u rad. Komandu mu šalje samo ispitivanje sa ekipom na mestu.");

    /// <summary>Takes a command from the system now: it has one, and it has been commissioned if that is required.</summary>
    private bool Commandable(int sw) => Model.IsRemote(sw) && (_rollout is null || _rollout.Commissioned[sw]) && (Model.IsSupplySwitch(sw) || _training?.Lost[sw] != true);

    /// <summary>
    /// What the server allows from its records. Whatever is no longer allowed stops at once: the control, automatic
    /// FLISR and the plans that count on a switch that is not commissioned any more.
    /// </summary>
    public void SetRollout(Rollout? rollout) => Update(field =>
    {
        if (rollout is not null && rollout.Commissioned.Length != Model.SwitchCount) throw new ArgumentException("One flag per switch is needed.", nameof(rollout));
        var before = _rollout;
        _rollout = rollout;
        _plannerModel = rollout is null ? Model : Model.WithSwitches([.. Model.Switches.Select(s => s.Remote && !rollout.Commissioned[s.Index] ? s with { Remote = false } : s)]);
        if (rollout?.ControlRefusal is { } refusal && field.Control)
        {
            field.Control = false;
            Log(System, L($"Isključeno upravljanje opremom: {refusal}"), Severity.Warning);
            StopControlledWork(L("upravljanje opremom nije dozvoljeno"));
        }
        if (rollout?.AutomaticRefusal is not null && _auto)
        {
            _auto = false;
            Log(System, L("FLISR režim: savetodavni, jer automatski rad više nije dozvoljen"), Severity.Warning);
        }
        foreach (var plan in _plans.Where(p => p.Status is PlanStatus.Executing or PlanStatus.Proposed).ToList())
        {
            if (!plan.Steps.Any(s => Model.Switches[s.Switch].Remote && !Commandable(s.Switch) && (before is null || before.Commissioned[s.Switch]))) continue;
            if (plan.Status == PlanStatus.Proposed) EndPlan(plan, PlanStatus.Dismissed);
            else
            {
                EndPlan(plan, PlanStatus.Aborted);
                Log(Flisr, L($"Plan prekinut{At(plan)}: aparat u planu više nije pušten u rad"), Severity.Critical);
            }
        }
        return true;
    });

    /// <summary>
    /// Tests the command of a switch that is not commissioned yet, with a crew on site who sees whether it moves.
    /// Everything else is checked as for any command.
    /// </summary>
    public CommandResult TestCommand(int sw, bool close, string user, string crew) => LiveCommand(field =>
    {
        var id = Model.SwitchId(sw);
        if (!Model.IsRemote(sw)) return new(false, L($"{id} nema komandu u spisku signala."));
        if (field.Setup.ReadOnly) return new(false, ReadOnlyRefusal);
        if (string.IsNullOrWhiteSpace(crew)) return new(false, L("Upiši ekipu koja je na mestu i vidi aparat."));
        if (_tests.TryGetValue(sw, out var running) && running.Outcome == CommissioningOutcome.Sent) return new(false, L($"Ispitivanje {id} je u toku."));
        if ((Model.IsSupplySwitch(sw) ? SupplyObstacle(sw - Model.Switches.Count, close, remote: true) : Refusal()) is { } reason)
        {
            Log(user, L($"Odbijeno ispitivanje komande za {id}: {reason}"), Severity.Warning);
            return new(false, reason);
        }
        Log(user, L($"Ispitivanje komande za {id}, ekipa na mestu: {crew.Trim()}"), Severity.Warning);
        _tests[sw] = new CommissioningTest(sw, close, Issue(sw, close, user), _now, user, crew.Trim());
        return new(true, L($"Ispitna komanda za {id} je poslata, čeka se potvrda položaja"));

        string? Refusal()
        {
            var reason = Interlock.Check(Model, _closed, _tags, FaultNodes(), sw, close, _available) ?? Obstacle(sw, remote: true);
            if (reason is null && RunningAt(Ends(sw)) is { } plan) reason = PlanRunning + At(plan);
            return reason;
        }
    });

    /// <summary>The dispatcher has recorded the outcome.</summary>
    public void ForgetTest(int sw) => Update(_ => _tests.Remove(sw));

    private void TestAnswered(int command, CommissioningOutcome outcome, string? reason = null)
    {
        foreach (var (sw, test) in _tests)
            if (test.Command == command && test.Outcome == CommissioningOutcome.Sent)
            {
                _tests[sw] = test with { Outcome = outcome, Reason = reason };
                return;
            }
    }

    public bool IsLive => _field is not null;

    /// <summary>A command has passed every check and has to be sent. Raised outside the lock.</summary>
    public event Action<PendingCommand>? CommandIssued;

    /// <summary>The real positions have to be asked for again.</summary>
    public event Action? RefreshWanted;

    private FieldState? CreateField(LiveSetup? setup, EngineState? state)
    {
        if (setup is null) return null;
        var field = new FieldState(Model, setup.For(Model));
        if (state is null) return field;
        field.Control = state.ControlEnabled && !setup.ReadOnly;
        // A state saved before the supply network was connected has only the first ones.
        if (state.TripHandled is { } handled && handled.Length <= Model.SwitchCount) handled.CopyTo(field.TripHandled, 0);
        if (state.LoadScale is { } scale && scale.Length == Model.Buses.Count) field.LoadScale = [.. scale];
        return field;
    }

    /// <summary>After a pause nobody knows what happened in the meantime, so nothing continues by itself.</summary>
    private void StopUnfinishedWork(EngineState state)
    {
        // A trip still has to be examined, once the real positions are known.
        _schedule.RemoveAll(t => t.Kind != TaskKind.DetectFault);
        _requests.Clear();
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Executing).ToList())
        {
            EndPlan(plan, PlanStatus.Aborted);
            Log(Flisr, L("Plan prekinut jer je rad sistema bio zaustavljen"), Severity.Critical);
        }
        foreach (var p in state.Pending)
            Log(System, L($"Komanda za {Model.SwitchId(p.Switch)} nije potvrđena pre zaustavljanja. Ishod se vidi iz položaja sa opreme."), Severity.Warning);
    }

    private void AdvanceLive(DateTime wall)
    {
        var gap = wall - _now;
        // The computer's clock was set back, for example at the end of summer time.
        if (gap < TimeSpan.FromSeconds(-2)) ShiftClock(gap);
        AdvanceStep(gap > TimeSpan.Zero ? gap : TimeSpan.Zero);
    }

    private void ShiftClock(TimeSpan by)
    {
        var field = _field!;
        _now += by;
        _lastHistory += by;
        for (var i = 0; i < _schedule.Count; i++) _schedule[i] = _schedule[i] with { Due = _schedule[i].Due + by };
        foreach (var times in new[] { _outSince, field.OpenedAt, field.TripAt, field.IndicatorAt, field.DoubtSince })
            for (var i = 0; i < times.Length; i++) times[i] += by;
        field.UnknownSince += by;
        ShiftOutages(by);
        ShiftPlants(by);
        _history.RemoveAll(p => p.Time > _now);
    }

    private void UpdateLiveInjections()
    {
        _unsolved = null;
        var solar = Demand.SolarFactor(_now) * (1 - 0.8 * _cloud);
        foreach (var b in Model.Buses)
        {
            _demand[b.Index] = b.PeakKw * Demand.Factor(b.Profile, _now) * _field!.LoadScale[b.Index];
        }
        UpdateProduction(solar);
    }

    /// <summary>Scales the demand of every measured feeder until the calculation agrees with the measurement.</summary>
    private void MatchMeasurements()
    {
        var field = _field!;
        for (var round = 0; round < 3; round++)
        {
            if (!_flow.Converged || !_topology.IsRadial) return;
            var ratio = new double[Model.Feeders.Count];
            Array.Fill(ratio, 1);
            var demand = new double[Model.Feeders.Count];
            foreach (var b in Model.Buses) if (_topology.NodeFeeder[b.Index] is >= 0 and var f) demand[f] += _demand[b.Index];
            foreach (var f in Model.Feeders)
            {
                var head = Model.Switches[f.HeadSwitch].Branch;
                if (demand[f.Index] < 0.1 || !_topology.IsLive(Model.BranchNode(head))) continue;
                if (field.FeederKw[f.Index] is { } kw) ratio[f.Index] = 1 + (kw - _flow.FeederKw[f.Index]) / demand[f.Index];
                else if (field.CurrentA[head] is { } amps && _flow.CurrentA[head] > 0.1) ratio[f.Index] = amps / _flow.CurrentA[head];
            }
            if (ratio.All(r => Math.Abs(r - 1) < 0.005)) return;
            foreach (var b in Model.Buses)
                if (_topology.NodeFeeder[b.Index] is >= 0 and var f)
                    field.LoadScale[b.Index] = Math.Clamp(field.LoadScale[b.Index] * Math.Clamp(ratio[f], 0.2, 5), 0.02, 5);
            UpdateLiveInjections();
            Recalculate();
            if (_flow.Converged) continue;
            // A measurement that makes no sense must not take the whole calculation down.
            Array.Fill(field.LoadScale, 1);
            UpdateLiveInjections();
            Recalculate();
            return;
        }
    }

    private double[]? VoltageTargets() => _field is not { } field ? VoltVarTargets()
        : [.. Model.Substations.Select(s => field.BusKv[s.Bus] is { } kv and > 0 ? kv / Model.Kv(s.Bus) : VoltageRegulator.TargetPu)];

    /// <summary>Bans, and switches the planner must not count on because nobody knows their position.</summary>
    private string?[] PlannerBans() => _field is not { } field ? _tags
        : [.. _tags.Select((tag, sw) => tag ?? (field.Positions[sw] == PositionQuality.Unknown ? L("položaj nije pouzdan") : null))];

    /// <summary>Why the equipment cannot be commanded now, besides the interlocks.</summary>
    private string? Obstacle(int sw) => Obstacle(sw, Commandable(sw));

    private string? Obstacle(int sw, bool remote)
    {
        if (_field is not { } field) return null;
        if (PendingAgainst(field, sw) is { } pending) return L($"Čeka se potvrda komande za {Model.SwitchId(pending.Switch)}");
        if (!remote) return null;
        if (!field.Control) return ControlOff;
        return field.Positions[sw] == PositionQuality.Unknown ? L($"Položaj {Model.SwitchId(sw)} nije pouzdan") : null;
    }

    /// <summary>
    /// A command whose outcome has to be known before this switch may move. In the supply network only one waits at a
    /// time, and one that gives supply to whole substations or takes it away waits alone in both networks.
    /// </summary>
    private PendingCommand? PendingAgainst(FieldState field, int sw)
    {
        if (field.Pending.Count == 0) return null;
        bool Moves(int number) => ChangesSupply(number - Model.Switches.Count, !IsClosed(number));
        if (Model.IsSupplySwitch(sw)) return field.Pending.Find(p => Model.IsSupplySwitch(p.Switch)) ?? (Moves(sw) ? field.Pending[0] : null);
        if (field.Pending.Find(p => Model.IsSupplySwitch(p.Switch) && Moves(p.Switch)) is { } above) return above;
        var concerned = Concerned(sw);
        return field.Pending.Find(p => !Model.IsSupplySwitch(p.Switch) && Concerned(p.Switch).Overlaps(concerned));
    }

    /// <summary>
    /// Feeders and dead parts that the switch separates or joins. Two commands whose outcome is not known yet
    /// must never meet in one of them: each could be harmless, and both together close a loop.
    /// </summary>
    private HashSet<int> Concerned(int sw)
    {
        var result = new HashSet<int>();
        foreach (var node in Ends(sw))
        {
            if (_topology.NodeFeeder[node] is >= 0 and var feeder) result.Add(-1 - feeder);
            else if (!_topology.IsLive(node)) result.UnionWith(Topology.Flood(Model, _closed, [node]));
        }
        return result;
    }

    // ---- commands ----------------------------------------------------------------------------

    private int Issue(int sw, bool close, string user, int planId = 0, int step = 0)
    {
        var field = _field!;
        var command = new PendingCommand(_nextId++, sw, close, _now, user, planId, step);
        field.Failures.Remove(sw);
        field.Pending.Add(command);
        field.Outbox.Add(command);
        Schedule(field.Setup.CommandTimeout, TaskKind.CommandTimeout, command.Id);
        Log(user, L($"Poslata komanda: {(close ? L("uključi") : L("isključi"))} {Model.SwitchId(sw)}"), Severity.Info);
        return command.Id;
    }

    /// <summary>False once the command has been answered or given up on. It must not be sent after that.</summary>
    public bool IsPending(int command)
    {
        lock (_gate) return _field?.Pending.Any(p => p.Id == command) ?? false;
    }

    /// <summary>The equipment refused the command, or it was never sent, so nothing has moved.</summary>
    public void CommandRejected(int id, string reason) => Update(field =>
    {
        if (field.Pending.Find(p => p.Id == id) is not { } command) return;
        field.Pending.Remove(command);
        field.Failures[command.Switch] = reason;
        TestAnswered(id, CommissioningOutcome.Failed, reason);
        Log(Field, L($"Komanda za {Model.SwitchId(command.Switch)} nije izvršena: {reason}"), Severity.Critical);
        StopPlan(command.PlanId, command.Step, L("komanda nije izvršena"));
    });

    private void CommandTimedOut(int id)
    {
        var field = _field!;
        if (field.Pending.Find(p => p.Id == id) is not { } command) return;
        field.Pending.Remove(command);
        field.Unconfirmed[command.Switch] = true;
        TestAnswered(id, CommissioningOutcome.Failed, L("oprema nije javila novi položaj"));
        field.Failures[command.Switch] = L("oprema nije javila novi položaj. Proveri aparat na terenu.");
        field.RefreshWanted = true;
        Log(Field, L($"Položaj {Model.SwitchId(command.Switch)} nije potvrđen posle komande. Proveri aparat na terenu."), Severity.Critical);
        StopPlan(command.PlanId, command.Step, L($"{Model.SwitchId(command.Switch)} nije potvrdio položaj"));
    }

    /// <summary>One step of a plan. The next one starts only after the new position has been reported.</summary>
    private void StartLiveStep(SwitchingPlan plan, int index, bool crewReady)
    {
        var step = plan.Steps[index];
        if (Obstacle(step.Switch) is { } obstacle) StopPlan(plan.Id, index, obstacle);
        else if (!crewReady && CrewNeededFirst(plan, index) is { } sw) SendCrew(sw, true, Flisr, plan.Id, index, standby: true);
        else if (Commandable(step.Switch)) Issue(step.Switch, step.Close, Flisr, plan.Id, index);
        else SendCrew(step.Switch, step.Close, Flisr, plan.Id, index);
    }

    /// <summary>
    /// Opening this switch leaves customers without supply until a crew closes another one. Their journey must
    /// not be a part of the interruption, so the crew has to be there before the switch is opened.
    /// </summary>
    private int? CrewNeededFirst(SwitchingPlan plan, int index)
    {
        if (plan.Steps[index].Close) return null;
        var stations = AreaOf(plan).Where(n => !Model.IsBranchNode(n) && _topology.IsLive(n)).ToList();
        var work = (bool[])_closed.Clone();
        work[plan.Steps[index].Switch] = false;
        foreach (var step in plan.Steps.Skip(index + 1).TakeWhile(s => s.Close))
        {
            var before = Topology.Trace(Model, work, plan.Substations);
            work[step.Switch] = true;
            if (Commandable(step.Switch)) continue;
            var after = Topology.Trace(Model, work, plan.Substations);
            if (stations.Any(n => !before.IsLive(n) && after.IsLive(n))) return step.Switch;
        }
        return null;
    }

    private void SendCrew(int sw, bool close, string user, int planId = 0, int step = 0, bool standby = false)
    {
        _jobs.Add(new CrewJob(_nextId++, sw, close, _now, user, planId, step, standby));
        Log(user, standby ? L($"Manipulacija za ekipu: zauzmi mesto kod {Model.SwitchId(sw)} i čekaj")
            : L($"Manipulacija za {(Model.IsSupplySwitch(sw) ? L("posadu") : L("ekipu"))}: {(close ? L("uključi") : L("isključi"))} {Model.SwitchId(sw)}"), Severity.Info);
    }

    /// <summary>
    /// The crew reports from its phone that it has done what was asked. Nothing moves: the dispatcher hears it, checks it
    /// and confirms, as when the crew calls.
    /// </summary>
    public CommandResult ReportCrew(int id, string user) => Command(() =>
    {
        var index = _jobs.FindIndex(j => j.Id == id);
        if (index < 0) return new(false, L("Manipulacija više ne čeka ekipu"));
        var job = _jobs[index];
        if (job.ReportedAt is not null) return new(false, L("Ekipa je to već javila, čeka se potvrda dispečera"));
        _jobs[index] = job with { ReportedBy = user, ReportedAt = _now };
        var name = Model.SwitchId(job.Switch);
        Log(user, job.Standby ? L($"Ekipa javlja da je na mestu kod {name}, čeka potvrdu dispečera")
            : L($"Ekipa javlja: {name} {(job.Close ? L("uključen") : L("isključen"))}, čeka potvrdu dispečera"), Severity.Warning);
        return new(true, L("Javljeno dispečeru"));
    });

    /// <summary>The crew has reported that the switch was operated.</summary>
    public CommandResult ConfirmCrew(int id, string user) => LiveCommand(field =>
    {
        if (_jobs.Find(j => j.Id == id) is not { } job) return new(false, L("Nalog više nije aktivan"));
        var name = Model.SwitchId(job.Switch);
        if (job.Standby)
        {
            _jobs.Remove(job);
            Log(user, L($"Ekipa je na mestu kod {name}"), Severity.Info);
            if (Running(job.PlanId) is null)
                return new(true, L("Plan više nije aktivan, pa se ništa ne uključuje"));
            RunPlanStep(job.PlanId, job.Step, crewReady: true);
            return new(true, L("Ekipa je na mestu, plan se nastavlja"));
        }
        if (field.Positions[job.Switch] == PositionQuality.Good && IsClosed(job.Switch) != job.Close)
            return new(false, L($"Prema opremi je {name} još {(job.Close ? L("isključen") : L("uključen"))}"));
        FinishJob(job, user);
        return new(true, L($"{name} je {(job.Close ? L("uključen") : L("isključen"))}"));
    });

    private void FinishJob(CrewJob job, string source)
    {
        _jobs.Remove(job);
        if (IsClosed(job.Switch) != job.Close)
        {
            SetPosition(job.Switch, job.Close);
            if (job.PlanId == 0) DropPlansAt(job.Switch, L($"ekipa je po drugom nalogu promenila položaj {Model.SwitchId(job.Switch)}"));
        }
        Log(source, L($"{Model.SwitchId(job.Switch)} {(job.Close ? L("uključen") : L("isključen"))} na terenu, potvrđeno"), Severity.Info);
        if (job.PlanId != 0) CompleteStep(job.PlanId, job.Step);
        else CalculatePlans();
    }

    public CommandResult CancelCrew(int id, string user) => LiveCommand(_ =>
    {
        if (_jobs.Find(j => j.Id == id) is not { } job) return new(false, L("Nalog više nije aktivan"));
        _jobs.Remove(job);
        Log(user, L($"Otkazan nalog ekipi za {Model.SwitchId(job.Switch)}"), Severity.Warning);
        StopPlan(job.PlanId, job.Step, L("nalog ekipi je otkazan"));
        return new(true, L("Nalog je otkazan"));
    });

    /// <summary>In the supply network the plans concerned are stopped together with the change of supply.</summary>
    private void DropPlansAt(int sw, string reason) { if (!Model.IsSupplySwitch(sw)) DropPlans(Ends(sw), reason); }

    /// <summary>Brings the picture in line with a position that no equipment reports.</summary>
    /// <param name="sw">Number of the switch in either network.</param>
    public CommandResult EnterPosition(int sw, bool closed, string user) => LiveCommand(field =>
    {
        var id = Model.SwitchId(sw);
        if (!Model.IsOperable(sw)) return new(false, L($"Na mestu {id} nema rasklopnog aparata"));
        if (field.Positions[sw] == PositionQuality.Good) return new(false, L($"Položaj {id} javlja oprema, pa ne može da se upiše ručno"));
        if (_jobs.Any(j => j.Switch == sw)) return new(false, L("Za ovaj aparat postoji nalog ekipi. Potvrdi ga ili otkaži."));
        if (IsClosed(sw) == closed) return new(false, L($"{id} je već upisan kao {(closed ? L("uključen") : L("isključen"))}"));
        DropPlansAt(sw, L($"ručno je promenjen položaj {id}"));
        SetPosition(sw, closed);
        CalculatePlans();
        Log(user, L($"Ručno upisan položaj: {id} {(closed ? L("uključen") : L("isključen"))}"), Severity.Warning);
        return new(true, L("Položaj je upisan"));
    });

    public CommandResult SetControl(bool enabled, string user) => LiveCommand(field =>
    {
        if (field.Control == enabled) return new(true, "");
        if (enabled && field.Setup.ReadOnly) return new(false, ReadOnlyRefusal);
        if (enabled && _rollout?.ControlRefusal is { } refusal) return new(false, refusal);
        field.Control = enabled;
        Log(user, enabled ? L("Uključeno upravljanje opremom") : L("Isključeno upravljanje opremom"), Severity.Warning);
        if (!enabled) StopControlledWork(L("upravljanje opremom je isključeno"));
        return new(true, enabled ? L("Upravljanje je uključeno") : L("Upravljanje je isključeno"));
    });

    private void StopControlledWork(string why)
    {
        _auto = false;
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Executing).ToList())
        {
            EndPlan(plan, PlanStatus.Aborted);
            Log(Flisr, L($"Plan prekinut{At(plan)}: {why}"), Severity.Critical);
        }
    }

    private CommandResult LiveCommand(Func<FieldState, CommandResult> action) => Command(() =>
        _field is { } field ? action(field) : new CommandResult(false, L("Moguće je samo u radu sa opremom")));

    // ---- what the equipment reports ------------------------------------------------------------

    /// <summary>Takes a batch of values received from the equipment.</summary>
    public void Receive(IReadOnlyList<FieldValue> values) => Update(field =>
    {
        var confirmed = new List<PendingCommand>();
        var indicated = false;
        var measured = true;
        foreach (var v in values)
        {
            measured &= v.Kind.IsMeasured();
            bool? state = v.Good ? v.Value > 0.5 : null;
            switch (v.Kind)
            {
                case SignalKind.Position:
                    TakePosition(field, v, confirmed);
                    break;
                case SignalKind.Trip:
                    if (state == true && !field.TripSeen[v.Element]) field.TripAt[v.Element] = _now;
                    field.Trip[v.Element] = state;
                    field.TripSeen[v.Element] = state ?? field.TripSeen[v.Element];
                    break;
                case SignalKind.Indicator:
                    if (state == true && !field.IndicatorSeen[v.Element]) field.IndicatorAt[v.Element] = _now;
                    indicated |= state == true && field.Indicator[v.Element] != true;
                    field.Indicator[v.Element] = state;
                    field.IndicatorSeen[v.Element] = state ?? field.IndicatorSeen[v.Element];
                    break;
                case SignalKind.Current: field.CurrentA[v.Element] = v.Good ? Math.Abs(v.Value) : null; break;
                case SignalKind.Power: field.FeederKw[v.Element] = v.Good ? v.Value : null; break;
                case SignalKind.Voltage: field.BusKv[v.Element] = v.Good ? v.Value : null; break;
                case SignalKind.Plant: field.PlantKw[v.Element] = v.Good ? v.Value : null; break;
            }
        }
        if (measured) return false; // shown with the next tick
        foreach (var command in confirmed)
        {
            Log(Field, L($"{Model.SwitchId(command.Switch)} {(command.Close ? L("uključen") : L("isključen"))}, položaj potvrđen"), Severity.Info);
            TestAnswered(command.Id, CommissioningOutcome.Confirmed);
            if (command.PlanId != 0) CompleteStep(command.PlanId, command.Step);
        }
        WatchTrips(field);
        if (indicated) ReviewZones(field);
        return true;
    });

    private void TakePosition(FieldState field, FieldValue v, List<PendingCommand> confirmed)
    {
        var sw = v.Element;
        if (!v.Good)
        {
            if (field.Setup.Telemetered[sw] && field.Positions[sw] != PositionQuality.Unknown)
            {
                field.Positions[sw] = PositionQuality.Unknown;
                if (!Model.IsSupplySwitch(sw)) Touch(Ends(sw));
            }
            return;
        }
        var close = v.Value > 0.5;
        if (field.Positions[sw] != PositionQuality.Good && !Model.IsSupplySwitch(sw)) Touch(Ends(sw));
        field.Positions[sw] = PositionQuality.Good;
        field.Unconfirmed[sw] = false;
        var command = field.Pending.Find(p => p.Switch == sw && p.Close == close);
        if (command is not null) { field.Pending.Remove(command); confirmed.Add(command); }
        if (IsClosed(sw) == close) return;

        field.Failures.Remove(sw);
        SetPosition(sw, close);
        field.TripHandled[sw] = !close && command is not null;
        field.OpenedAt[sw] = close ? null : _now;
        if (command is not null) return;
        if (_jobs.Find(j => j.Switch == sw && j.Close == close && !j.Standby) is { } job) { FinishJob(job, Field); return; }
        var name = Model.SwitchId(sw);
        var at = v.DeviceTime is { } t ? L($" (vreme uređaja {t:HH:mm:ss.fff})") : "";
        Log(Field, L($"{name} {(close ? L("uključen") : L("isključen"))} bez komande iz sistema{at}"), Severity.Warning);
        DropPlansAt(sw, L($"položaj {name} se promenio mimo sistema"));
        CalculatePlans();
    }

    public void SetLinks(IReadOnlyList<LinkState> links) => Update(field =>
    {
        foreach (var link in links)
        {
            var before = field.Links.FirstOrDefault(l => l.Name == link.Name);
            if (link.Connected == (before?.Connected ?? false)) continue;
            Log(Field, link.Connected ? L($"Uspostavljena veza: {link.Name}") : L($"Prekinuta veza: {link.Name}"), link.Connected ? Severity.Info : Severity.Warning);
        }
        field.Links = links;
    });

    // ---- faults ------------------------------------------------------------------------------

    /// <summary>A breaker that opened together with a protection signal is a fault, unless reclosing succeeds.</summary>
    private void WatchTrips(FieldState field)
    {
        foreach (var f in Model.Feeders)
        {
            var sw = f.HeadSwitch;
            if (!Tripped(field, sw) || _schedule.Any(t => t.Kind == TaskKind.DetectFault && t.Id == sw)) continue;
            Log(Protection, L($"Ispad prekidača {Model.Switches[sw].Id}"), Severity.Critical);
            NoteTrip(sw);
            Schedule(field.Setup.Reclosing, TaskKind.DetectFault, sw);
        }
        // There is no search for the fault above the substations. The dispatcher is told what has tripped.
        foreach (var s in Model.Supply?.Switches ?? [])
        {
            if (field.SupplyTrips.Contains(s.Index) || !Tripped(field, Model.SupplySwitchNumber(s.Index))) continue;
            field.SupplyTrips.Add(s.Index);
            Log(Protection, L($"Ispad prekidača {s.Id}"), Severity.Critical);
            NoteTrip(s.Id);
        }
    }

    private bool Tripped(FieldState field, int sw)
    {
        if (!field.Setup.Trip[sw] || !field.Setup.Telemetered[sw] || IsClosed(sw) || field.TripHandled[sw] || _faults.Any(f => f.TrippedBreaker == sw)) return false;
        if (field.OpenedAt[sw] is not { } opened) return field.Trip[sw] == true; // it was open before anybody was watching
        // The signal may be a short pulse. One that has been on since some earlier trip says nothing about this opening.
        return field.TripAt[sw] is { } trip && (trip - opened).Duration() <= TripWindow;
    }

    /// <summary>
    /// Breakers that have just opened by themselves, while nobody can say yet whether the fault is permanent.
    /// Until then nothing may bring voltage back except the reclosing device itself.
    /// </summary>
    private List<int> Undecided() => _field is not { } field ? [] : [.. Model.Feeders.Select(f => f.HeadSwitch).Distinct().Where(sw => !_closed[sw] &&
        (_schedule.Any(t => t.Kind == TaskKind.DetectFault && t.Id == sw)
            || (field.Setup.Trip[sw] && !field.TripHandled[sw] && _now - field.OpenedAt[sw] <= TripWindow && _faults.All(f => f.TrippedBreaker != sw))))];

    private void DetectFault(int sw)
    {
        var field = _field!;
        if (_closed[sw] || field.TripHandled[sw] || _faults.Any(f => f.TrippedBreaker == sw)) return;
        if (field.Positions[sw] == PositionQuality.Unknown)
        {
            Schedule(UnknownRetry, TaskKind.DetectFault, sw);
            return;
        }
        field.TripHandled[sw] = true;
        var before = (bool[])_closed.Clone();
        before[sw] = true;
        var (zone, indicators, clear, entry) = FindZone(field, sw, before, _topology.After(Model, before, sw));
        var occurred = field.OpenedAt[sw] ?? _now;
        (zone, entry, _) = NarrowByStations(zone, entry, occurred);
        var fault = new Fault(_nextId++, -1, occurred, sw, indicators, zone, FaultStage.Suspected) { Clear = clear, Entry = entry };
        _faults.Add(fault);
        field.BeforeFault[fault.Id] = before;
        NoteTrip(sw, fault.Id);
        Log(Protection, L($"Trajan kvar na izvodu {Model.Feeders[Model.FeederOfHead(sw)].Id}, prolazak struje kvara na {indicators.Count - 1} indikatora"), Severity.Critical);
        if (!clear) Log(Flisr, L("Indikatori se ne slažu, pa je ceo izvod sumnjiv. Plan se neće izvršiti automatski."), Severity.Warning);
        PlanAfterFault(fault, NewFault, execute: true);
    }

    /// <summary>Section of the feeder that contains the fault, from the indicators that can be trusted.</summary>
    private (HashSet<int> Zone, List<int> Indicators, bool Clear, int Entry) FindZone(FieldState field, int breaker, bool[] before, Topology topology)
    {
        var feeder = Model.FeederOfHead(breaker);
        var start = (Earlier(field.OpenedAt[breaker], field.TripAt[breaker]) ?? _now) - IndicatorWindow;
        var on = Model.Switches.Where(s => s.Index != breaker && before[s.Index] && field.Indicator[s.Index] == true
            && field.IndicatorAt[s.Index] >= start && topology.NodeFeeder[Model.BranchNode(s.Branch)] == feeder).Select(s => s.Index).ToList();

        // Fault current flows along one path, and every working indicator on it must have seen it.
        bool Silent(int sw) => field.Setup.Indicator[sw] && field.Indicator[sw] == false;
        var clear = topology.IsRadial;
        if (on.Count > 0)
        {
            var deepest = on.Select(sw => topology.PathToSource(Model, Model.BranchNode(Model.Switches[sw].Branch)).Append(sw).ToHashSet()).MaxBy(p => p.Count)!;
            clear &= on.All(deepest.Contains) && !deepest.Any(sw => sw != breaker && Silent(sw));
        }
        List<int> indicators = clear ? [breaker, .. on] : [breaker];
        return (SwitchingPlanner.Locate(Model, before, topology, indicators, clear ? Silent : _ => false), indicators, clear, SwitchingPlanner.Entry(Model, topology, indicators));

        static DateTime? Earlier(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;
    }

    private static string ZoneChanged => L("zona kvara je promenjena");

    /// <summary>An indicator that reports late changes the suspected section. Work based on the old one must stop.</summary>
    private void ReviewZones(FieldState field)
    {
        for (var i = 0; i < _faults.Count; i++)
        {
            var fault = _faults[i];
            if (fault.Stage != FaultStage.Suspected || !field.BeforeFault.TryGetValue(fault.Id, out var before)) continue;
            var (zone, indicators, clear, entry) = FindZone(field, fault.TrippedBreaker, before, Trace(before));
            (zone, entry, _) = NarrowByStations(zone, entry, fault.OccurredAt);
            if (zone.SetEquals(fault.Nodes)) continue;
            Forget(fault.Nodes);
            Touch(zone.Union(fault.Nodes));
            _faults[i] = fault with { Nodes = zone, Indicators = indicators, Clear = clear, Entry = entry };
            Log(Flisr, L("Novi signal indikatora je promenio zonu kvara"), Severity.Critical);
            PlanAfterFault(_faults[i], ZoneChanged, execute: false, fault.Nodes);
        }
    }

    /// <summary>The crew has found the place.</summary>
    public CommandResult SetFaultPlace(int faultId, int branch, string user) => LiveCommand(_ =>
    {
        var i = _faults.FindIndex(f => f.Id == faultId);
        if (i < 0) return new(false, L("Kvar je već zaključen"));
        if (!_faults[i].Nodes.Contains(Model.BranchNode(branch))) return new(false, L("Deonica nije u zoni kvara"));
        if (RunningAt(_faults[i].Nodes) is { } running) return new(false, PlanRunning + At(running));
        Forget(_faults[i].Nodes);
        _faults[i] = _faults[i] with { Branch = branch, Stage = FaultStage.Located, Nodes = Model.SolidSection(Model.BranchNode(branch)) };
        Touch(_faults[i].Nodes);
        NoteFaultPlace(_faults[i]);
        Log(user, L($"Kvar lociran na deonici {Model.Branches[branch].Id}"), Severity.Warning);
        Ask(PlanKind.ManualRestoration, _faults[i], execute: false);
        CalculatePlans();
        return new(true, L("Mesto kvara je upisano"));
    });

    /// <summary>The fault is repaired, or there was none. The section may be energised again.</summary>
    public CommandResult CloseFault(int faultId, string user) => LiveCommand(field =>
    {
        if (_faults.Find(f => f.Id == faultId) is not { } fault) return new(false, L("Kvar je već zaključen"));
        if (RunningAt(fault.Nodes) is { } running) return new(false, PlanRunning + At(running));
        _faults.Remove(fault);
        NoteRepair(fault);
        field.BeforeFault.Remove(fault.Id);
        Log(user, L($"Zaključen kvar: ispad {Model.Switches[fault.TrippedBreaker].Id} u {fault.OccurredAt:HH:mm}"), Severity.Warning);
        PlanAfterRepair(fault);
        return new(true, L("Kvar je zaključen"));
    });

    // ---- common ------------------------------------------------------------------------------

    private void LiveAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (_field is not { } field) return;
        foreach (var link in field.Links.Where(l => !l.Connected && _now - l.Since >= LinkGrace))
            current[$"link:{link.Name}"] = (Severity.Critical, L($"Nema veze sa opremom: {link.Name}"));
        var unknown = Enumerable.Range(0, Model.SwitchCount).Where(sw => field.Positions[sw] == PositionQuality.Unknown).Select(Model.SwitchId).ToList();
        field.UnknownSince = unknown.Count > 0 ? field.UnknownSince ?? _now : null;
        if (_now - field.UnknownSince >= PositionGrace)
            current["positions"] = (Severity.Warning, L($"Položaj nije pouzdan: {string.Join(", ", unknown.Take(5))}{(unknown.Count > 5 ? L($" i još {unknown.Count - 5}") : "")}"));
        foreach (var id in Enumerable.Range(0, Model.SwitchCount).Where(sw => field.Unconfirmed[sw]).Select(Model.SwitchId))
            current[$"command:{id}"] = (Severity.Critical, L($"{id}: komanda nije potvrđena, proveri aparat na terenu"));
        if (!_topology.IsRadial)
            current["loop"] = (Severity.Warning, L("Prema položajima aparata mreža je u petlji ili u paralelnom radu. Proračun je samo procena."));
        foreach (var s in Model.Substations)
        {
            var dead = field.BusKv[s.Bus] is { } kv && kv < ShadowCheck.LiveVoltage * Model.Kv(s.Bus) && _topology.IsLive(s.Bus);
            field.DoubtSince[s.Index] = dead || _doubtful.Contains(s.Index) ? field.DoubtSince[s.Index] ?? _now : null;
            // The voltage follows the switching a moment later.
            if (_now - field.DoubtSince[s.Index] >= PositionGrace)
                current[$"doubt:{s.Index}"] = (Severity.Critical, dead
                    ? L($"Na sabirnici {s.Name} nema napona, a po položajima aparata ima napajanje. Proveri mrežu iznad nje.")
                    : L($"Na sabirnici {s.Name} je izmeren napon, a po položajima aparata 110 i 35 kV nema napajanje. Proveri te položaje."));
        }
    }

    private LiveStatus? BuildLiveStatus() => _field is not { } field ? null
        : new LiveStatus(field.Setup.Trial, field.Control, [.. field.Positions], [.. field.Pending], field.Links,
            [.. field.CurrentA], [.. field.FeederKw], [.. field.BusKv], Undecided(), new Dictionary<int, string>(field.Failures))
            {
                ReadOnly = field.Setup.ReadOnly,
                Rollout = _rollout is { } r ? r with { Commissioned = [.. r.Commissioned] } : null,
                Tests = new Dictionary<int, CommissioningTest>(_tests),
            };

    private void Update(Action<FieldState> action) => Update(field => { action(field); return true; });

    private void Update(Func<FieldState, bool> action)
    {
        lock (_gate)
        {
            if (_retired || _field is not { } field || !action(field)) return;
            Recalculate();
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    /// <summary>Everything that others have to hear about, always outside the lock.</summary>
    private void Publish()
    {
        var refresh = false;
        PendingCommand[] commands = [];
        if (_field is { } field)
        {
            lock (_gate)
            {
                commands = [.. field.Outbox];
                field.Outbox.Clear();
                (refresh, field.RefreshWanted) = (field.RefreshWanted, false);
            }
        }
        foreach (var command in commands)
        {
            if (CommandIssued is { } send) send(command);
            else CommandRejected(command.Id, L("nema veze sa opremom"));
        }
        if (refresh) RefreshWanted?.Invoke();
        Changed?.Invoke();
    }
}
