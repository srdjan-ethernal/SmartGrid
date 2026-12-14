namespace SmartGrid.Core;

/// <summary>
/// The running system: the process, either simulated or reported by real equipment, plus the DMS functions on
/// top of it (estimation, voltage control, alarms, FLISR). All members are thread safe; readers use
/// <see cref="Snapshot"/>, which is never modified after it has been published.
/// </summary>
public sealed partial class GridEngine
{
    public static readonly TimeSpan FaultLocatingTime = TimeSpan.FromMinutes(45);
    public static readonly TimeSpan RepairTime = TimeSpan.FromHours(3);
    public static readonly TimeSpan SustainedInterruption = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RestorationHorizon = TimeSpan.FromHours(4);
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);
    private const int EventLength = 500;
    private const string System = "Sistem";
    private const string Flisr = "FLISR";

    private readonly Lock _gate = new();
    private readonly Random _random;
    private readonly List<ScheduledTask> _schedule = [];
    private readonly List<GridEvent> _unsavedEvents = [];
    private readonly List<HistoryPoint> _unsavedHistory = [];
    private readonly bool[] _closed;
    private readonly string?[] _tags;
    private readonly int[] _taps;
    private readonly bool[] _tapManual;
    private readonly double[] _noise;
    private readonly double[] _demand;
    private readonly double[] _pv;
    private readonly DateTime?[] _outSince;
    private readonly List<Fault> _faults = [];
    private readonly List<CrewJob> _jobs = [];
    private readonly Dictionary<string, Alarm> _alarms = [];
    private readonly List<GridEvent> _events = [];
    private readonly List<HistoryPoint> _history = [];

    private DateTime _now;
    private DateTime _lastHistory;
    private bool _running = true;
    private int _speed = 10;
    private bool _auto = true;
    private double _cloud = 0.25;
    private SwitchingPlan? _plan;
    private Topology _topology;
    private PowerFlowResult _flow;
    private long _sequence;
    private int _nextId = 1;
    private double _customerMinutes, _ensKwh;
    private long _sustained, _momentary;
    private bool _warmingUp;
    private bool _retired;
    private long _revision;

    public GridModel Model { get; }
    public GridSnapshot Snapshot { get; private set; }

    /// <summary>Raised after a new snapshot is published, outside the engine lock.</summary>
    public event Action? Changed;

    /// <summary>Grows with every change worth saving at once. Passing time alone does not change it.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public GridEngine(GridModel model, DateTime start, int seed = 1, bool warmUp = true, LiveSetup? live = null)
    {
        Model = model;
        _field = CreateField(live, null);
        // Simulated trends must never be shown as if they had been measured.
        if (live is not null) (warmUp, _auto, _speed) = (false, false, 1);
        _random = new Random(seed);
        _closed = model.NormalState();
        _tags = new string?[model.Switches.Count];
        _taps = new int[model.Substations.Count];
        _tapManual = new bool[model.Substations.Count];
        _noise = new double[model.Buses.Count];
        _demand = new double[model.Buses.Count];
        _pv = new double[model.Buses.Count];
        _outSince = new DateTime?[model.Buses.Count];
        _outageOf = new Guid[model.Buses.Count];
        _tagOrders = new int[model.Switches.Count];
        _now = warmUp ? start.AddDays(-1) : start;
        _lastHistory = _now - HistoryInterval;
        _topology = Topology.Trace(model, _closed);
        UpdateInjections();
        _flow = VoltageRegulator.SolveSettled(model, _topology, NetLoads(), _taps);

        if (warmUp)
        {
            // One simulated day, so trends are not empty when the first operator opens the page.
            _warmingUp = true;
            while (_now < start) AdvanceCore(HistoryInterval);
            _warmingUp = false;
            _alarms.Clear();
        }
        else
        {
            Recalculate();
        }
        Log(System, live is null ? "Sistem pokrenut, mreža u osnovnom uklopnom stanju"
            : "Početak rada sa opremom. Dok se ne jave položaji, prikazano je osnovno uklopno stanje.", Severity.Info);
        Snapshot = BuildSnapshot();
    }

    private GridEngine(GridModel model, EngineState state, IEnumerable<HistoryPoint> history, IEnumerable<GridEvent> events, int seed,
        string source, string message, LiveSetup? live, DateTime? wall = null)
    {
        Model = model;
        _field = CreateField(live, state);
        _random = new Random(seed);
        _closed = [.. state.Closed];
        _tags = [.. state.Tags];
        _taps = [.. state.Taps];
        _tapManual = [.. state.TapManual];
        _outSince = [.. state.OutSince];
        _outageOf = new Guid[model.Buses.Count];
        _tagOrders = state.TagOrders is { } orders ? [.. orders] : new int[model.Switches.Count];
        _noise = new double[model.Buses.Count];
        _demand = new double[model.Buses.Count];
        _pv = new double[model.Buses.Count];
        _faults = [.. state.Faults];
        _jobs = [.. state.CrewJobs];
        _schedule = [.. state.Schedule];
        _alarms = state.Alarms.ToDictionary(a => a.Key);
        _plan = state.Plan;
        _now = state.Time;
        _running = state.Running;
        _speed = state.Speed;
        _auto = state.AutoFlisr;
        _cloud = state.Cloudiness;
        _sequence = state.NextSequence;
        _nextId = state.NextId;
        _customerMinutes = state.CustomerMinutes;
        _ensKwh = state.EnergyNotSuppliedKwh;
        _sustained = state.SustainedInterruptions;
        _momentary = state.MomentaryInterruptions;
        _history = [.. history.OrderBy(p => p.Time)];
        _events = [.. events.Take(EventLength)];
        _lastHistory = _history.Count > 0 ? _history[^1].Time : _now - HistoryInterval;
        UpdateInjections();
        _topology = Topology.Trace(model, _closed);
        _flow = PowerFlow.Solve(model, _topology, NetLoads(), _taps, allowLoops: IsLive);
        LoadOutages(state.Outages ?? []);
        TrackOutages(-1, null); // a state saved before outages were recorded
        if (IsLive)
        {
            // With equipment, the time without the system has really passed.
            if (wall < _now) ShiftClock(wall.Value - _now);
            else if (wall is { } now) MoveClock(now);
            StopUnfinishedWork(state);
        }
        Log(source, message, Severity.Info);
        Snapshot = BuildSnapshot();
    }

    // ---- persistence -------------------------------------------------------------------------

    /// <summary>Continues from a saved state. Grid time resumes where it stopped.</summary>
    /// <param name="events">Latest events, newest first.</param>
    /// <param name="wall">Present time, used only with equipment.</param>
    public static GridEngine Restore(GridModel model, EngineState state, IEnumerable<HistoryPoint> history,
        IEnumerable<GridEvent> events, int seed = 1, LiveSetup? live = null, DateTime? wall = null)
    {
        if (state.Live != live is not null || state.Trial != (live?.Trial ?? false))
            throw new InvalidOperationException("The saved state belongs to another mode of operation.");
        if (state.ModelFingerprint != EngineState.Fingerprint(model))
            throw new InvalidOperationException("The saved state belongs to a different network model.");
        return new GridEngine(model, state, history, events, seed, System, "Sistem ponovo pokrenut, vraćeno poslednje sačuvano stanje", live, wall);
    }

    /// <summary>
    /// Takes over the work of this engine with another network model. Real switch positions, operation
    /// bans and running interruptions are carried over by identifier. Call <see cref="Retire"/> first.
    /// </summary>
    /// <param name="live">Connections of the new model, when this engine works with equipment. Control starts switched off.</param>
    public GridEngine ContinueWith(GridModel next, string user, int seed = 1, LiveSetup? live = null)
    {
        if (IsLive != live is not null) throw new InvalidOperationException("The mode of operation cannot change together with the network.");
        var state = PrepareSave().State with { ControlEnabled = false };
        if (IsLive) state = state with { AutoFlisr = false };
        var change = NetworkChange.Plan(Model, state, next);
        if (change.Blockers.Count > 0) throw new InvalidOperationException(string.Join(" ", change.Blockers));
        var message = $"Aktivirana mreža {next.Name}: {next.Buses.Count(b => !b.IsSource)} stanica, {next.Branches.Count} deonica";
        if (EngineState.Fingerprint(next) == state.ModelFingerprint)
        {
            var same = new GridEngine(next, state with { Outages = [] }, Snapshot.History, Snapshot.Events, seed, user, message, live);
            same.ReplaceOutages(state.Outages ?? []);
            return same;
        }

        var engine = new GridEngine(next, state.Time, seed, live: live);
        engine.TakeOver(state, change, Snapshot.Events, user, message);
        if (_field is { } field && engine._field is { } taken && change.SameNetwork)
        {
            var handled = Model.Switches.Where(s => field.TripHandled[s.Index]).Select(s => s.Id).ToHashSet();
            foreach (var s in next.Switches) taken.TripHandled[s.Index] = handled.Contains(s.Id);
        }
        return engine;
    }

    private void TakeOver(EngineState state, NetworkChange change, IEnumerable<GridEvent> events, string user, string message)
    {
        change.Closed.CopyTo(_closed, 0);
        change.Tags.CopyTo(_tags, 0);
        change.TagOrders.CopyTo(_tagOrders, 0);
        change.OutSince.CopyTo(_outSince, 0);
        change.TapManual.CopyTo(_tapManual, 0);
        for (var i = 0; i < _taps.Length; i++) if (_tapManual[i]) _taps[i] = change.Taps[i];
        (_running, _speed, _auto) = (state.Running, state.Speed, state.AutoFlisr);
        if (change.SameNetwork)
            (_customerMinutes, _ensKwh, _sustained, _momentary) =
                (state.CustomerMinutes, state.EnergyNotSuppliedKwh, state.SustainedInterruptions, state.MomentaryInterruptions);
        _unsavedEvents.Clear();
        _events.Clear();
        _events.AddRange(events);
        Log(user, message, Severity.Info);
        Recalculate();
        foreach (var b in Model.Buses)
        {
            if (_topology.IsLive(b.Index)) _outSince[b.Index] = null;
            else _outSince[b.Index] ??= _now;
        }
        if (change.SameNetwork) TakeOverOutages(state.Outages ?? []);
        TrackOutages(-1, null);
        UpdateAlarms();
        Snapshot = BuildSnapshot();
    }

    /// <summary>Stops time and refuses commands, so that the state can be handed over to a successor.</summary>
    public void Retire() { lock (_gate) _retired = true; }

    /// <summary>Cancels <see cref="Retire"/> when the handover did not succeed.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _retired = false;
            // Reports from the equipment were not taken in the meantime.
            if (_field is { } field) field.RefreshWanted = true;
        }
        Publish();
    }

    /// <summary>Takes audit entries made while the predecessor was already retired.</summary>
    public void Adopt(IEnumerable<GridEvent> events)
    {
        lock (_gate)
        {
            foreach (var entry in events) { _unsavedEvents.Add(entry); _events.Insert(0, entry); }
            _revision++;
            Snapshot = BuildSnapshot();
        }
    }

    /// <summary>Returns the state with all entries not confirmed yet by <see cref="ConfirmSaved"/>.</summary>
    public SaveBatch PrepareSave()
    {
        lock (_gate)
        {
            return new SaveBatch(new EngineState
            {
                ModelFingerprint = EngineState.Fingerprint(Model),
                Time = _now, Running = _running, Speed = _speed, AutoFlisr = _auto, Cloudiness = _cloud,
                Closed = [.. _closed], Tags = [.. _tags], Taps = [.. _taps], TapManual = [.. _tapManual],
                OutSince = [.. _outSince], Faults = [.. _faults], CrewJobs = [.. _jobs], Alarms = [.. _alarms.Values],
                Schedule = [.. _schedule], Plan = _plan, NextSequence = _sequence, NextId = _nextId,
                CustomerMinutes = _customerMinutes, EnergyNotSuppliedKwh = _ensKwh,
                SustainedInterruptions = _sustained, MomentaryInterruptions = _momentary,
                Live = IsLive, Trial = _field?.Setup.Trial ?? false, ControlEnabled = _field?.Control ?? false,
                TripHandled = _field is null ? null : [.. _field.TripHandled], LoadScale = _field is null ? null : [.. _field.LoadScale],
                Pending = _field is null ? [] : [.. _field.Pending],
                Network = Model.Name, TagOrders = [.. _tagOrders], Outages = OutagesWithEnergy(),
            }, [.. _unsavedEvents], [.. _unsavedHistory], [.. _unsavedOutages.Values]);
        }
    }

    public void ConfirmSaved(SaveBatch batch)
    {
        lock (_gate)
        {
            _unsavedEvents.RemoveRange(0, batch.Events.Count);
            _unsavedHistory.RemoveRange(0, batch.History.Count);
            foreach (var o in batch.Outages)
                if (_unsavedOutages.TryGetValue(o.Id, out var latest) && latest.Version == o.Version) _unsavedOutages.Remove(o.Id);
        }
    }

    /// <summary>Records an action that does not change the grid, such as signing in.</summary>
    public void Audit(string user, string text)
    {
        lock (_gate)
        {
            Log(user, text, Severity.Info);
            Snapshot = BuildSnapshot();
        }
        Changed?.Invoke();
    }

    // ---- time --------------------------------------------------------------------------------

    /// <summary>Advances by real elapsed time multiplied by the selected speed. With equipment, time is always the real one.</summary>
    public void Tick(TimeSpan real, DateTime? wall = null)
    {
        lock (_gate)
        {
            if (_retired || (!_running && !IsLive)) return;
            if (IsLive) AdvanceLive(wall ?? _now + real);
            else AdvanceCore(real * _speed);
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    /// <summary>Advances simulated time directly.</summary>
    public void Advance(TimeSpan simulated)
    {
        lock (_gate)
        {
            AdvanceCore(simulated);
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    private void AdvanceCore(TimeSpan span)
    {
        // Long steps are split so that demand, regulators, alarms and trends are never sampled too coarsely.
        for (; span > HistoryInterval; span -= HistoryInterval) AdvanceStep(HistoryInterval);
        AdvanceStep(span);
    }

    private void AdvanceStep(TimeSpan span)
    {
        var target = _now + span;
        // Due actions run at their own time, so outage durations do not depend on the tick length.
        while (_schedule.Where(s => s.Due <= target).OrderBy(s => s.Due).ThenBy(s => s.Sequence).FirstOrDefault() is { } next)
        {
            _schedule.Remove(next);
            MoveClock(next.Due);
            Run(next);
        }
        MoveClock(target);
        UpdateInjections();
        Recalculate();
        if (IsLive) MatchMeasurements();
        var targets = VoltageTargets();
        for (var i = 0; i < 3 && VoltageRegulator.Step(Model, _flow, _taps, _tapManual, targets); i++) Recalculate();
        UpdateAlarms();
        RecordHistory();
    }

    private void MoveClock(DateTime to)
    {
        if (to <= _now) return;
        var hours = (to - _now).TotalHours;
        foreach (var b in Model.Buses)
        {
            if (_topology.IsLive(b.Index)) continue;
            var energy = _demand[b.Index] * hours;
            _ensKwh += energy;
            if (_outageOf[b.Index] is var id && id != Guid.Empty) _outageEnergy[id] += energy;
        }
        _now = to;
    }

    private void Schedule(TimeSpan delay, TaskKind kind, int id, int step = 0) =>
        _schedule.Add(new ScheduledTask(_now + delay, _sequence++, kind, id, step));

    private void Run(ScheduledTask task)
    {
        _revision++;
        switch (task.Kind)
        {
            case TaskKind.CrewJob: RunCrewJob(task.Id); break;
            case TaskKind.LocateFault: LocateFault(task.Id); break;
            case TaskKind.FinishRepair: FinishRepair(task.Id); break;
            case TaskKind.PlanStep: RunPlanStep(task.Id, task.Step); break;
            case TaskKind.CommandTimeout: CommandTimedOut(task.Id); break;
            case TaskKind.DetectFault: DetectFault(task.Id); break;
        }
    }

    // ---- process -----------------------------------------------------------------------------

    private void UpdateInjections()
    {
        if (IsLive) { UpdateLiveInjections(); return; }
        _cloud = Math.Clamp(_cloud + (_random.NextDouble() - 0.5) * 0.04 + (0.3 - _cloud) * 0.01, 0, 0.9);
        var solar = Demand.SolarFactor(_now) * (1 - 0.8 * _cloud);
        foreach (var b in Model.Buses)
        {
            _noise[b.Index] = _noise[b.Index] * 0.9 + (_random.NextDouble() - 0.5) * 0.02;
            _demand[b.Index] = b.PeakKw * Demand.Factor(b.Profile, _now) * (1 + _noise[b.Index]);
            _pv[b.Index] = b.PvKwp * solar;
        }
    }

    private BusLoads NetLoads()
    {
        var kw = new double[Model.Buses.Count];
        var kvar = new double[Model.Buses.Count];
        foreach (var b in Model.Buses)
        {
            kw[b.Index] = _demand[b.Index] - _pv[b.Index];
            kvar[b.Index] = _demand[b.Index] * Math.Tan(Math.Acos(b.PowerFactor));
        }
        return new BusLoads(kw, kvar);
    }

    private void Recalculate()
    {
        _topology = Topology.Trace(Model, _closed);
        _flow = PowerFlow.Solve(Model, _topology, NetLoads(), _taps, allowLoops: IsLive);
    }

    /// <summary>Applies one switch position and keeps the interruption records in step with it.</summary>
    private void SetSwitch(int sw, bool close)
    {
        var before = _topology;
        _closed[sw] = close;
        Recalculate();
        foreach (var b in Model.Buses)
        {
            var live = _topology.IsLive(b.Index);
            if (!live && _outSince[b.Index] is null) _outSince[b.Index] = _now;
            else if (live && _outSince[b.Index] is { } since)
            {
                var duration = _now - since;
                if (duration > SustainedInterruption)
                {
                    _sustained += b.Customers;
                    _customerMinutes += b.Customers * duration.TotalMinutes;
                }
                else _momentary += b.Customers;
                _outSince[b.Index] = null;
            }
        }
        TrackOutages(sw, before);
    }

    /// <summary>Everything that may contain a fault, including what has just tripped and is not examined yet.</summary>
    private HashSet<int> FaultNodes()
    {
        var nodes = _faults.SelectMany(f => f.Nodes).ToHashSet();
        foreach (var sw in Undecided()) nodes.UnionWith(Topology.Flood(Model, _closed, [Model.BranchNode(Model.Switches[sw].Branch)]));
        return nodes;
    }

    // ---- operator commands -------------------------------------------------------------------

    public SwitchPreview Preview(int sw, bool close)
    {
        lock (_gate)
        {
            var reason = Interlock.Check(Model, _closed, _tags, FaultNodes(), sw, close) ?? Obstacle(sw);
            if (reason is null && _plan?.Status == PlanStatus.Executing) reason = PlanRunning;
            if (reason is null && _jobs.Any(j => j.Switch == sw)) reason = "Ekipa je već upućena na ovaj aparat";
            if (reason is not null) return new SwitchPreview(false, reason, 0, 0);
            var after = (bool[])_closed.Clone();
            after[sw] = close;
            var topology = Topology.Trace(Model, after);
            var lost = Model.Buses.Where(b => _topology.IsLive(b.Index) && !topology.IsLive(b.Index)).Sum(b => b.Customers);
            var gained = Model.Buses.Where(b => !_topology.IsLive(b.Index) && topology.IsLive(b.Index)).Sum(b => b.Customers);
            return new SwitchPreview(true, null, lost, gained);
        }
    }

    /// <summary>Operates a remote switch at once, or sends a crew to a manual one.</summary>
    public CommandResult Operate(int sw, bool close, string user) => Command(() =>
    {
        var s = Model.Switches[sw];
        var preview = Preview(sw, close);
        if (!preview.Allowed)
        {
            Log(user, $"Odbijena komanda za {s.Id}: {preview.Reason}", Severity.Warning);
            return new CommandResult(false, preview.Reason!);
        }
        DismissProposal();
        if (IsLive)
        {
            if (s.Remote) Issue(sw, close, user);
            else SendCrew(sw, close, user);
            return new CommandResult(true, s.Remote ? $"Komanda za {s.Id} je poslata, čeka se potvrda položaja" : $"Ekipa je poslata do {s.Id}");
        }
        if (s.Remote)
        {
            SetSwitch(sw, close);
            Log(user, $"{s.Id} {(close ? "uključen" : "isključen")} daljinski", Severity.Info);
            return new CommandResult(true, $"{s.Id} je {(close ? "uključen" : "isključen")}");
        }

        var job = new CrewJob(_nextId++, sw, close, _now + SwitchingPlanner.CrewTravel, user);
        _jobs.Add(job);
        Log(user, $"Ekipa upućena da {(close ? "uključi" : "isključi")} {s.Id}", Severity.Info);
        Schedule(SwitchingPlanner.CrewTravel, TaskKind.CrewJob, job.Id);
        return new CommandResult(true, $"Ekipa je upućena na {s.Id}");
    });

    private void RunCrewJob(int id)
    {
        if (_jobs.Find(j => j.Id == id) is not { } job) return;
        _jobs.Remove(job);
        // The network may have changed while the crew was travelling.
        if (Interlock.Check(Model, _closed, _tags, FaultNodes(), job.Switch, job.Close) is { } reason)
        {
            Log("Ekipa", $"Manipulacija nije izvršena: {reason}", Severity.Warning);
            return;
        }
        SetSwitch(job.Switch, job.Close);
        Log("Ekipa", $"{Model.Switches[job.Switch].Id} {(job.Close ? "uključen" : "isključen")} ručno", Severity.Info);
    }

    public CommandResult SetTag(int sw, string? tag, string user) => Command(() =>
    {
        if (_tagOrders[sw] is var order and not 0) return new CommandResult(false, $"Zabrana pripada nalogu {order} i ukida se iz tog naloga");
        _tags[sw] = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        var id = Model.Switches[sw].Id;
        Log(user, _tags[sw] is null ? $"Uklonjena zabrana manipulacije na {id}" : $"Zabrana manipulacije na {id}: {_tags[sw]}", Severity.Info);
        return new CommandResult(true, _tags[sw] is null ? "Zabrana je uklonjena" : "Zabrana je postavljena");
    });

    private static readonly CommandResult NoRegulator = new(false, "Regulator transformatora nije povezan sa sistemom");

    public CommandResult SetTapManual(int substation, bool manual, string user) => Command(() =>
    {
        if (IsLive) return NoRegulator;
        _tapManual[substation] = manual;
        Log(user, $"{Model.Substations[substation].Name}: regulacija napona {(manual ? "ručno" : "automatski")}", Severity.Info);
        return new CommandResult(true, manual ? "Ručna regulacija" : "Automatska regulacija");
    });

    public CommandResult MoveTap(int substation, int step, string user) => Command(() =>
    {
        if (IsLive) return NoRegulator;
        var name = Model.Substations[substation].Name;
        if (!_tapManual[substation]) return new CommandResult(false, "Regulacija je automatska");
        var next = _taps[substation] + Math.Sign(step);
        if (Math.Abs(next) > PowerFlow.MaxTap) return new CommandResult(false, "Regulator je u krajnjem položaju");
        _taps[substation] = next;
        Log(user, $"{name}: regulator u položaju {next:+0;-0;0}", Severity.Info);
        return new CommandResult(true, $"Položaj {next:+0;-0;0}");
    });

    public CommandResult Acknowledge(string? key, string user) => Command(() =>
    {
        var count = 0;
        foreach (var alarm in _alarms.Values.Where(a => !a.Acknowledged && (key is null || a.Key == key)).ToList())
        {
            _alarms[alarm.Key] = alarm with { Acknowledged = true };
            count++;
        }
        if (count > 0) Log(user, $"Potvrđeno alarma: {count}", Severity.Info);
        return new CommandResult(true, $"Potvrđeno: {count}");
    });

    public CommandResult SetAutoFlisr(bool auto, string user) => Command(() =>
    {
        if (auto && _field is { Control: false }) return new CommandResult(false, ControlOff);
        _auto = auto;
        Log(user, $"FLISR režim: {(auto ? "automatski" : "savetodavni")}", Severity.Info);
        return new CommandResult(true, "Režim je promenjen");
    });

    public CommandResult SetClock(bool running, int speed, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, "U radu sa opremom vreme je stvarno");
        _running = running;
        _speed = Math.Clamp(speed, 1, 600);
        Log(user, running ? $"Brzina simulacije {_speed}×" : "Simulacija pauzirana", Severity.Info);
        return new CommandResult(true, "");
    });

    public CommandResult ApprovePlan(int id, string user) => Command(() =>
    {
        if (_plan is not { Status: PlanStatus.Proposed } plan || plan.Id != id)
            return new CommandResult(false, "Predlog više nije važeći");
        if (_field is { } field)
        {
            if (!field.Control && plan.Steps.Any(s => Model.Switches[s.Switch].Remote)) return new CommandResult(false, ControlOff);
            if (plan.Steps.Count > 0 && Obstacle(plan.Steps[0].Switch) is { } obstacle) return new CommandResult(false, obstacle);
            if (!_topology.IsRadial) return new CommandResult(false, InLoop);
        }
        var fresh = Rebuild(plan.Kind);
        // Conditions may have moved since the proposal was made. Run exactly what the operator saw, or ask again.
        if (fresh.Steps.Count == 0)
        {
            DismissProposal();
            Log(Flisr, "Stanje mreže se promenilo, predlog je povučen", Severity.Warning);
            return new CommandResult(false, $"Stanje mreže se promenilo, pa je predlog povučen. {fresh.Note}".Trim());
        }
        if (plan.Steps.Count == 0 || !SwitchingPlanner.StillValid(Model, _closed, PlannerBans(), FaultNodes(), Forecast(), _taps, plan, fresh))
        {
            _plan = fresh;
            Log(Flisr, "Stanje mreže se promenilo, predlog je ponovo izračunat", Severity.Warning);
            return new CommandResult(false, "Stanje mreže se promenilo. Proverite novi predlog.");
        }
        Log(user, "Plan manipulacija odobren", Severity.Info);
        Execute(plan);
        return new CommandResult(true, "Plan se izvršava");
    });

    public CommandResult DismissPlan(int id, string user) => Command(() =>
    {
        if (_plan is not { IsActive: true } plan || plan.Id != id) return new CommandResult(false, "Plan više nije aktivan");
        var executing = plan.Status == PlanStatus.Executing;
        _plan = plan with { Status = executing ? PlanStatus.Aborted : PlanStatus.Dismissed };
        Log(user, executing ? "Izvršavanje plana prekinuto" : "Predlog odbijen", Severity.Warning);
        return new CommandResult(true, "Plan je zatvoren");
    });

    private const string InLoop = "Mreža je u petlji ili paralelnom radu, pa plan ne može da se izračuna";

    /// <summary>Builds a new proposal for the present state.</summary>
    public CommandResult RequestPlan(PlanKind kind, string user) => Command(() =>
    {
        if (_plan?.Status == PlanStatus.Executing) return new CommandResult(false, PlanRunning);
        if (!_topology.IsRadial) return new CommandResult(false, InLoop);
        if (Undecided() is [var tripped, ..]) return new CommandResult(false, $"Još se ne zna da li je ispad {Model.Switches[tripped].Id} trajan kvar");
        if (kind == PlanKind.ReturnToNormal && _faults.Count > 0) return new CommandResult(false, "Kvar još nije otklonjen");
        if (kind != PlanKind.ReturnToNormal && _faults.Count == 0) return new CommandResult(false, "Nema aktivnog kvara");
        var plan = Rebuild(kind);
        if (plan.Steps.Count == 0) return new CommandResult(false, plan.Note ?? "Nema potrebnih manipulacija");
        _plan = plan;
        Log(user, "Zatražen predlog plana manipulacija", Severity.Info);
        return new CommandResult(true, "Predlog je spreman");
    });

    // ---- faults ------------------------------------------------------------------------------

    /// <summary>Simulates a permanent short circuit on a live cable.</summary>
    public CommandResult InjectFault(int branch, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, "U radu sa opremom kvar ne može da se simulira");
        var node = Model.BranchNode(branch);
        if (!_topology.IsLive(node)) return new CommandResult(false, "Deonica nije pod naponom");

        Log(user, $"Simuliran kvar na deonici {Model.Branches[branch].Id}", Severity.Info);
        var path = _topology.PathToSource(Model, node).ToList();
        var breaker = path.First(sw => Model.Switches[sw].Kind == SwitchKind.CircuitBreaker);
        var indicators = path.Where(sw => sw == breaker || Model.Switches[sw].Remote).ToList();
        var zone = SwitchingPlanner.Locate(Model, _closed, _topology, indicators);
        var fault = new Fault(_nextId++, branch, _now, breaker, indicators, zone, FaultStage.Suspected);
        _faults.Add(fault);
        SetSwitch(breaker, false);
        Log("Zaštita", $"Ispad prekidača {Model.Switches[breaker].Id}, prolazak struje kvara na {indicators.Count} indikatora", Severity.Critical);
        Schedule(FaultLocatingTime, TaskKind.LocateFault, fault.Id);

        if (_plan is { IsActive: true } running)
            _plan = running with { Status = PlanStatus.Aborted };
        Propose(PlanKind.Restoration, execute: _auto);
        return new CommandResult(true, "Kvar je simuliran");
    });

    private void LocateFault(int id)
    {
        var i = _faults.FindIndex(f => f.Id == id);
        if (i < 0) return;
        _faults[i] = _faults[i] with
        {
            Stage = FaultStage.Located,
            Nodes = Model.SolidSection(Model.BranchNode(_faults[i].Branch)),
        };
        NoteFaultPlace(_faults[i]);
        Log("Ekipa", $"Kvar lociran na deonici {Model.Branches[_faults[i].Branch].Id}", Severity.Warning);
        TryStartRepairs();
        // Crews are involved from here on, so this plan always waits for the operator.
        if (_plan?.Status != PlanStatus.Executing) Propose(PlanKind.ManualRestoration, execute: false);
    }

    private void TryStartRepairs()
    {
        if (IsLive) return; // people say when a repair starts and ends
        for (var i = 0; i < _faults.Count; i++)
        {
            var fault = _faults[i];
            var cable = Model.Branches[fault.Branch];
            if (fault.Stage != FaultStage.Located || !IsIsolated(cable)) continue;
            _faults[i] = fault with { Stage = FaultStage.UnderRepair, RepairDueAt = _now + RepairTime };
            Log("Ekipa", $"Deonica {cable.Id} izolovana, popravka počela", Severity.Info);
            Schedule(RepairTime, TaskKind.FinishRepair, fault.Id);
        }
    }

    /// <summary>True when every apparatus around the cable is open.</summary>
    private bool IsIsolated(Branch cable) => Model.SolidSection(Model.BranchNode(cable.Index))
        .SelectMany(Model.SwitchesAt).All(sw => !_closed[sw] || !Model.Switches[sw].IsOperable);

    private void FinishRepair(int id)
    {
        if (_faults.Find(f => f.Id == id) is not { } fault) return;
        _faults.Remove(fault);
        NoteRepair(fault);
        Log("Ekipa", $"Popravka deonice {Model.Branches[fault.Branch].Id} završena", Severity.Info);
        if (_plan?.Status == PlanStatus.Executing) return;
        Propose(_faults.Count == 0 ? PlanKind.ReturnToNormal : PlanKind.ManualRestoration, execute: false);
    }

    // ---- plans -------------------------------------------------------------------------------

    private SwitchingPlan Rebuild(PlanKind kind)
    {
        var loads = Forecast();
        return kind == PlanKind.ReturnToNormal
            ? SwitchingPlanner.ReturnToNormal(Model, _closed, PlannerBans(), loads, _taps, _nextId++, _now)
            : SwitchingPlanner.Restore(Model, _closed, PlannerBans(), FaultNodes(), loads, _taps,
                kind == PlanKind.ManualRestoration, _nextId++, _now);
    }

    private void Propose(PlanKind kind, bool execute)
    {
        var plan = Rebuild(kind);
        if (plan.Steps.Count == 0)
        {
            DismissProposal();
            Log(Flisr, plan.Note ?? "Nema manipulacija koje bi poboljšale stanje", Severity.Info);
            return;
        }
        _plan = plan;
        Log(Flisr, $"Plan sa {plan.Steps.Count} manipulacija, bez napona {plan.CustomersOutBefore} → {plan.CustomersOutAfter} potrošača", Severity.Info);
        if (execute) Execute(plan);
    }

    private void DismissProposal()
    {
        if (_plan is { Status: PlanStatus.Proposed } plan) _plan = plan with { Status = PlanStatus.Dismissed };
    }

    private void Execute(SwitchingPlan plan)
    {
        _plan = plan with { Status = PlanStatus.Executing };
        ScheduleStep(plan.Id, 0);
    }

    private void ScheduleStep(int planId, int index) =>
        Schedule(IsLive ? TimeSpan.Zero : _plan!.Steps[index].Delay, TaskKind.PlanStep, planId, index);

    private void RunPlanStep(int planId, int index, bool crewReady = false)
    {
        if (_plan is not { Status: PlanStatus.Executing } plan || plan.Id != planId) return;
        var step = plan.Steps[index];
        if (Interlock.Check(Model, _closed, _tags, FaultNodes(), step.Switch, step.Close) is { } reason)
        {
            StopPlan(planId, index, reason);
            return;
        }
        if (IsLive) { StartLiveStep(plan, index, crewReady); return; }
        SetSwitch(step.Switch, step.Close);
        CompleteStep(planId, index);
    }

    private void CompleteStep(int planId, int index)
    {
        if (_plan is not { Status: PlanStatus.Executing } plan || plan.Id != planId) return;
        var step = plan.Steps[index];
        var steps = plan.Steps.ToArray();
        steps[index] = step with { Status = StepStatus.Done, DoneAt = _now };
        var last = index == steps.Length - 1;
        _plan = plan with { Steps = steps, Status = last ? PlanStatus.Completed : PlanStatus.Executing };
        Log(Flisr, $"{Model.Switches[step.Switch].Id} {(step.Close ? "uključen" : "isključen")} ({step.Reason.ToLowerInvariant()})", Severity.Info);
        TryStartRepairs();
        if (!last) { ScheduleStep(planId, index + 1); return; }

        Log(Flisr, $"Plan završen, bez napona {_topology.CustomersOut(Model)} potrošača", Severity.Info);
        // Something may have been located or repaired while this plan was running.
        if (!_topology.IsRadial) return;
        if (_faults.Any(f => f.Stage == FaultStage.Located)) Propose(PlanKind.ManualRestoration, false);
        else if (plan.Kind != PlanKind.ReturnToNormal && _faults.Count == 0) Propose(PlanKind.ReturnToNormal, false);
    }

    // ---- alarms, history ---------------------------------------------------------------------

    private void UpdateAlarms()
    {
        var current = new Dictionary<string, (Severity Severity, string Text)>();

        foreach (var f in _faults)
            current[$"fault:{f.Id}"] = (Severity.Critical,
                $"Ispad {Model.Switches[f.TrippedBreaker].Id}: " + (f.Located
                    ? $"kvar na deonici {Model.Branches[f.Branch].Id}"
                    : "kvar u zoni " + ZoneText(f)));

        var deadStations = Model.Buses.Where(b => !_topology.IsLive(b.Index)).ToList();
        if (deadStations.Count > 0)
            current["outage"] = (Severity.Critical, $"Bez napona: {deadStations.Count} TS, {deadStations.Sum(b => b.Customers)} potrošača");

        foreach (var s in Model.Switches.Where(s => _tagOrders[s.Index] != 0 && _closed[s.Index]))
            current[$"work:{s.Id}"] = (Severity.Critical, $"{s.Id} je uključen, a pod zabranom je zbog naloga {_tagOrders[s.Index]}. Upozori ekipu.");
        LiveAlarms(current);
        foreach (var br in Model.Branches)
            Limit($"load:{br.Id}", (_field?.CurrentA[br.Index] ?? _flow.CurrentA[br.Index]) / br.Cable.AmpacityA * 100, 80, 100, 3, $"Opterećenje deonice {br.Id}");
        foreach (var s in Model.Substations)
            Limit($"trafo:{s.Index}", _flow.SubstationLoadingPercent[s.Index], 80, 100, 3, $"Opterećenje transformatora {s.Name}");
        foreach (var b in Model.Buses.Where(b => !double.IsNaN(_flow.VoltagePu[b.Index])))
        {
            var voltage = _field?.BusKv[b.Index] / Model.NominalKv ?? _flow.VoltagePu[b.Index];
            Limit($"volt:{b.Id}", Math.Abs(voltage - 1) * 100, 5, 10, 0.3, $"{(voltage < 1 ? "Nizak" : "Visok")} napon {b.Id}: odstupanje");
        }

        foreach (var (key, (severity, text)) in current)
        {
            if (_alarms.TryGetValue(key, out var existing) && existing.Active)
            {
                var worse = severity > existing.Severity;
                _alarms[key] = existing with { Severity = severity, Text = text, Acknowledged = existing.Acknowledged && !worse };
            }
            else
            {
                _alarms[key] = new Alarm(key, severity, text, _now, null, false);
                Log("Alarm", text, severity);
            }
        }
        foreach (var alarm in _alarms.Values.Where(a => a.Active && !current.ContainsKey(a.Key)).ToList())
        {
            _alarms[alarm.Key] = alarm with { ClearedAt = _now };
            Log("Alarm", $"Prestao: {alarm.Text}", Severity.Info);
        }
        // An alarm leaves the list only when its cause is gone and somebody has seen it.
        foreach (var alarm in _alarms.Values.Where(a => !a.Active && a.Acknowledged).ToList()) _alarms.Remove(alarm.Key);

        void Limit(string key, double value, double warning, double critical, double hysteresis, string text)
        {
            var active = _alarms.TryGetValue(key, out var a) && a.Active;
            if (value < warning - (active ? hysteresis : 0)) return;
            var stillCritical = active && a!.Severity == Severity.Critical && value >= critical - hysteresis;
            current[key] = (value >= critical || stillCritical ? Severity.Critical : Severity.Warning, $"{text} {value:0.0}%");
        }
    }

    private string ZoneText(Fault f)
    {
        var cables = f.Nodes.Where(Model.IsBranchNode).Select(n => Model.Branches[Model.BranchOfNode(n)].Id).ToList();
        return string.Join(", ", cables.Take(6)) + (cables.Count > 6 ? $" i još {cables.Count - 6} deonica" : "");
    }

    private void RecordHistory()
    {
        if (_now - _lastHistory < HistoryInterval) return;
        _lastHistory = _now;
        var point = new HistoryPoint(_now, Served(_demand), Served(_pv), _flow.SubstationKw.Sum(), _flow.LossesKw,
            _flow.MinVoltagePu, _flow.MaxVoltagePu, (double[])_flow.FeederKw.Clone());
        _history.Add(point);
        _unsavedHistory.Add(point);
        _history.RemoveAll(p => p.Time < _now - HistoryWindow);
    }

    private double Served(double[] values) => Model.Buses.Where(b => _topology.IsLive(b.Index)).Sum(b => values[b.Index]);

    private void Log(string source, string text, Severity severity)
    {
        if (_warmingUp) return;
        _revision++;
        var entry = new GridEvent(_now, source, text, severity, DateTime.UtcNow);
        _unsavedEvents.Add(entry);
        _events.Insert(0, entry);
        if (_events.Count > EventLength) _events.RemoveAt(_events.Count - 1);
    }

    private CommandResult Command(Func<CommandResult> action)
    {
        CommandResult result;
        lock (_gate)
        {
            if (_retired) return new CommandResult(false, "Mreža je upravo zamenjena. Stranica se ponovo učitava.");
            _revision++;
            result = action();
            TryStartRepairs();
            Recalculate();
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
        return result;
    }

    private Reliability BuildReliability()
    {
        var minutes = _customerMinutes;
        var sustained = _sustained;
        foreach (var b in Model.Buses)
        {
            if (_outSince[b.Index] is not { } since || _now - since <= SustainedInterruption) continue;
            minutes += b.Customers * (_now - since).TotalMinutes;
            sustained += b.Customers;
        }
        return new Reliability(Model.TotalCustomers, minutes, sustained, _momentary, _ensKwh);
    }

    private GridSnapshot BuildSnapshot() => new(
        _now, _running, _speed, _auto,
        (bool[])_closed.Clone(), (string?[])_tags.Clone(), (int[])_taps.Clone(), (bool[])_tapManual.Clone(),
        _topology, _flow, (double[])_demand.Clone(), (double[])_pv.Clone(), _cloud,
        [.. _faults], _plan, [.. _jobs],
        [.. _alarms.Values.OrderByDescending(a => a.Active).ThenByDescending(a => a.Severity).ThenByDescending(a => a.RaisedAt)],
        [.. _events], [.. _history], BuildReliability(), _topology.CustomersOut(Model),
        _closed.AsSpan().SequenceEqual(Model.NormalPositions)) { Live = BuildLiveStatus(), Outages = OutagesWithEnergy(), TagOrders = [.. _tagOrders] };
}
