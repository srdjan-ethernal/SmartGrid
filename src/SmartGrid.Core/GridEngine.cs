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
    internal static readonly TimeSpan RestorationHorizon = TimeSpan.FromHours(4);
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
    private Topology _topology;
    private PowerFlowResult _flow;
    /// <summary>Substations where something has changed since the flows were solved, null when the loads did, so everywhere.</summary>
    private HashSet<int>? _unsolved;
    private long _sequence;
    private int _nextId = 1;
    private double _customerMinutes, _ensKwh;
    private long _sustained, _momentary;
    private bool _warmingUp;
    private bool _retired;
    private string? _fingerprint;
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
        (_rollout, _plannerModel) = (live is { Gated: true } ? Rollout.Closed(model.SwitchCount) : null, model);
        // Simulated trends must never be shown as if they had been measured.
        if (live is not null) (warmUp, _auto, _speed) = (false, false, 1);
        _random = new Random(seed);
        _closed = model.NormalState();
        if (model.Supply is { } supply) (_supplyClosed, _supplyTags, _supplyTaps, _supplySolver) = (supply.NormalState(), new string?[supply.Switches.Count], new int[supply.Elements.Count], new SupplySolver(model));
        _tags = new string?[model.Switches.Count];
        _taps = new int[model.Substations.Count];
        _tapManual = new bool[model.Substations.Count];
        _capOff = new bool[model.Capacitors.Count];
        _noise = new double[model.Buses.Count];
        _demand = new double[model.Buses.Count];
        _pv = new double[model.Buses.Count];
        _outSince = new DateTime?[model.Buses.Count];
        _outageOf = new Guid[model.Buses.Count];
        _tagOrders = new int[model.Switches.Count];
        (_holder, _touched, _movedBy) = (new int[model.NodeCount], new long[model.NodeCount], new int[model.Switches.Count]);
        (_plantKw, _plantPossible, _curtailed, _plantRequests, _pvReturns) = (new double[model.Plants.Count], new double[model.Plants.Count],
            new Curtailment?[model.Plants.Count], new PlantRequest?[model.Plants.Count], new DateTime[model.Buses.Count]);
        _now = warmUp ? start.AddDays(-1) : start;
        _lastHistory = _now - HistoryInterval;
        UpdateAvailability();
        _topology = Trace(_closed);
        UpdateInjections();
        _flow = VoltageRegulator.SolveSettled(model, _topology, NetLoads(), _taps);
        for (var i = 0; i < 3 && SolveSupply(); i++) _flow = VoltageRegulator.SolveSettled(model, _topology, NetLoads(), _taps);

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
        Log(System, live is null ? L("Sistem pokrenut, mreža u osnovnom uklopnom stanju")
            : L("Početak rada sa opremom. Dok se ne jave položaji, prikazano je osnovno uklopno stanje."), Severity.Info);
        Snapshot = BuildSnapshot();
    }

    private GridEngine(GridModel model, EngineState state, IEnumerable<HistoryPoint> history, IEnumerable<GridEvent> events, int seed,
        string source, string message, LiveSetup? live, DateTime? wall = null)
    {
        Model = model;
        _field = CreateField(live, state);
        (_rollout, _plannerModel) = (live is { Gated: true } ? Rollout.Closed(model.SwitchCount) : null, model);
        _random = new Random(seed);
        _closed = [.. state.Closed];
        _tags = [.. state.Tags];
        _taps = [.. state.Taps];
        _tapManual = [.. state.TapManual];
        _capOff = CapacitorsOf(state);
        if (model.Supply is { } supply)
        {
            _supplyClosed = state.SupplyClosed is { } positions && positions.Length == supply.Switches.Count ? [.. positions] : supply.NormalState();
            _supplyTags = state.SupplyTags is { } bans && bans.Length == supply.Switches.Count ? [.. bans] : new string?[supply.Switches.Count];
            _supplyTaps = state.SupplyTaps is { } taps && taps.Length == supply.Elements.Count ? [.. taps] : new int[supply.Elements.Count];
            _supplySolver = new SupplySolver(model);
        }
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
        (_holder, _touched) = (new int[model.NodeCount], new long[model.NodeCount]);
        _movedBy = state.MovedBy is { } moved ? [.. moved] : new int[model.Switches.Count];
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
        _openHour = state.OpenLoadHour;
        _events = [.. events.Take(EventLength)];
        _lastHistory = _history.Count > 0 ? _history[^1].Time : _now - HistoryInterval;
        (_plantKw, _plantPossible, _curtailed, _plantRequests, _pvReturns) = (new double[model.Plants.Count], new double[model.Plants.Count],
            new Curtailment?[model.Plants.Count], new PlantRequest?[model.Plants.Count], new DateTime[model.Buses.Count]);
        UpdateAvailability();
        _topology = Trace(_closed);
        LoadPlants(state);
        LoadVoltVar(state);
        LoadEarthFaults(state);
        LoadProtectionGroups(state);
        UpdateInjections();
        _flow = PowerFlow.Solve(model, _topology, NetLoads(), _taps, allowLoops: IsLive);
        if (SolveSupply()) _flow = PowerFlow.Solve(model, _topology, NetLoads(), _taps, allowLoops: IsLive);
        LoadPlans(state);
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
        return new GridEngine(model, state, history, events, seed, System, L("Sistem ponovo pokrenut, vraćeno poslednje sačuvano stanje"), live, wall);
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
        var message = L($"Aktivirana mreža {next.Name}: {next.Buses.Count(b => !b.IsSource)} stanica, {next.Branches.Count} deonica");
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
            foreach (var sw in Enumerable.Range(0, Model.SwitchCount).Where(sw => field.TripHandled[sw]))
                if (next.FindSwitch(Model.SwitchId(sw)) is >= 0 and var same) taken.TripHandled[same] = true;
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
        CapacitorsOf(state).CopyTo(_capOff, 0);
        (_running, _speed, _auto, _congestion) = (state.Running, state.Speed, state.AutoFlisr, state.Congestion ?? CongestionMode.Off);
        if (change.SameNetwork)
            (_customerMinutes, _ensKwh, _sustained, _momentary) =
                (state.CustomerMinutes, state.EnergyNotSuppliedKwh, state.SustainedInterruptions, state.MomentaryInterruptions);
        _unsavedEvents.Clear();
        _events.Clear();
        _events.AddRange(events);
        Log(user, message, Severity.Info);
        if (change.SupplyClosed is { } positions) positions.CopyTo(_supplyClosed, 0);
        change.SupplyTags.CopyTo(_supplyTags, 0);
        UpdateAvailability();
        _topology = Trace(_closed);
        if (change.SameNetwork) LoadPlants(state);
        LoadVoltVar(state);
        if (change.SameNetwork) LoadEarthFaults(state);
        if (change.SameNetwork) LoadProtectionGroups(state);
        UpdateInjections();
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
            CalculatePlans();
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
            return new SaveBatch(WithProtectionGroups(WithEarthFaults(WithVoltVar(WithPlants(new EngineState
            {
                ModelFingerprint = _fingerprint ??= EngineState.Fingerprint(Model),
                Time = _now, Running = _running, Speed = _speed, AutoFlisr = _auto, Cloudiness = _cloud,
                Closed = [.. _closed], Tags = [.. _tags], Taps = [.. _taps], TapManual = [.. _tapManual],
                CapacitorsOff = [.. Model.Capacitors.Where(c => _capOff[c.Index]).Select(c => c.Id)],
                OutSince = [.. _outSince], Faults = [.. _faults], CrewJobs = [.. _jobs], Alarms = [.. _alarms.Values],
                Schedule = [.. _schedule], Plans = [.. _plans], PlanRequests = [.. _requests], MovedBy = [.. _movedBy], NextSequence = _sequence, NextId = _nextId,
                CustomerMinutes = _customerMinutes, EnergyNotSuppliedKwh = _ensKwh,
                SustainedInterruptions = _sustained, MomentaryInterruptions = _momentary,
                Live = IsLive, Trial = _field?.Setup.Trial ?? false, ControlEnabled = _field?.Control ?? false,
                TripHandled = _field is null ? null : [.. _field.TripHandled], LoadScale = _field is null ? null : [.. _field.LoadScale],
                Pending = _field is null ? [] : [.. _field.Pending],
                Network = Model.Name, TagOrders = [.. _tagOrders], Outages = OutagesWithEnergy(),
                SupplyClosed = _supplySolver is null ? null : [.. _supplyClosed], SupplyTaps = _supplySolver is null ? null : [.. _supplyTaps],
                SupplyTags = _supplySolver is null ? null : [.. _supplyTags],
                OpenLoadHour = OpenHour(),
            })))), [.. _unsavedEvents], [.. _unsavedHistory], [.. _unsavedOutages.Values]) { Curtailments = UnsavedCurtailments(), LoadHours = [.. _unsavedLoad], Feeders = _unsavedLoad.Count == 0 ? [] : [.. Model.Feeders.Select(f => f.Id)] };
        }
    }

    public void ConfirmSaved(SaveBatch batch)
    {
        lock (_gate)
        {
            _unsavedEvents.RemoveRange(0, batch.Events.Count);
            _unsavedHistory.RemoveRange(0, batch.History.Count);
            _unsavedLoad.RemoveRange(0, batch.LoadHours.Count);
            foreach (var o in batch.Outages)
                if (_unsavedOutages.TryGetValue(o.Id, out var latest) && latest.Version == o.Version) _unsavedOutages.Remove(o.Id);
            foreach (var c in batch.Curtailments)
                if (_unsavedCurtailments.TryGetValue(c.Id, out var latest) && latest.Version == c.Version) _unsavedCurtailments.Remove(c.Id);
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
        if (IsLive) FollowVoltages();
        UpdateInjections();
        Recalculate();
        if (IsLive) MatchMeasurements();
        var targets = VoltageTargets();
        for (var i = 0; i < 3 && Regulate(targets); i++) Recalculate();
        WatchExpectedLoad();
        ManageCongestion();
        UpdateAlarms();
        RecordHistory();
        CalculatePlans(); // what was left from before a restart
    }

    private void MoveClock(DateTime to)
    {
        if (to <= _now) return;
        var hours = (to - _now).TotalHours;
        foreach (var b in Model.Buses)
        {
            if (Supplied(b.Index)) continue;
            var energy = _demand[b.Index] * hours;
            _ensKwh += energy;
            if (_outageOf[b.Index] is var id && id != Guid.Empty) _outageEnergy[id] += energy;
        }
        CountCurtailed(hours);
        MoveIslands(hours);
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
        _unsolved = null;
        if (IsLive) { UpdateLiveInjections(); return; }
        // The clouds of a simulation drift towards those of the forecast, when one is known, so that what it forecasts comes about.
        var usual = _sky.FirstOrDefault(w => w.From <= _now && _now < w.To)?.CloudPercent / 100 ?? 0.3;
        _cloud = Math.Clamp(_cloud + (_random.NextDouble() - 0.5) * 0.04 + (usual - _cloud) * 0.01, 0, 0.9);
        var solar = Demand.SolarFactor(_now) * (1 - 0.8 * _cloud);
        foreach (var b in Model.Buses)
        {
            _noise[b.Index] = _noise[b.Index] * 0.9 + (_random.NextDouble() - 0.5) * 0.02;
            _demand[b.Index] = b.PeakKw * Demand.Factor(b.Profile, _now) * (1 + _noise[b.Index]) * (_training?.Load[b.Index] ?? 1);
        }
        UpdateProduction(solar);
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
        return new BusLoads(kw, kvar) { SupplyPu = _supplyPu, CapacitorsOff = _capOff.Length == 0 ? null : (bool[])_capOff.Clone() };
    }

    /// <summary>Brings the flows in line with loads, positions and taps. In a large network a command concerns only a small part of them.</summary>
    private void Recalculate()
    {
        // The supply network follows, and the substations whose supply voltage it moves are solved once more.
        for (var pass = 0; ; pass++)
        {
            if (_unsolved is null) _flow = PowerFlow.Solve(Model, _topology, NetLoads(), _taps, allowLoops: IsLive);
            else if (_unsolved.Count > 0) _flow = PowerFlow.Update(Model, _topology, NetLoads(), _taps, _flow, _unsolved, allowLoops: IsLive);
            _unsolved = [];
            if (pass == 2 || !SolveSupply()) break;
        }
    }

    private void Unsolved(int node) { if (_topology.NodeSubstation[node] is >= 0 and var s) _unsolved?.Add(s); }

    private bool Regulate(double[]? targets)
    {
        var before = (int[])_taps.Clone();
        if (!VoltageRegulator.Step(Model, _flow, _taps, _tapManual, targets, _topology)) return false;
        for (var i = 0; i < _taps.Length; i++) if (_taps[i] != before[i]) _unsolved?.Add(i);
        return true;
    }

    /// <summary>Applies one switch position and keeps the interruption records in step with it.</summary>
    private void SetSwitch(int sw, bool close)
    {
        var before = _topology;
        _closed[sw] = close;
        _movedBy[sw] = 0;
        LookSoon();
        Touch(Ends(sw));
        // Flows are solved once, after everything that happens at the same moment.
        foreach (var node in Ends(sw)) Unsolved(node);
        _topology = _topology.After(Model, _closed, sw, _sources);
        foreach (var node in Ends(sw)) Unsolved(node);
        if (!_topology.IsRadial || !before.IsRadial) _unsolved = null;
        Interruptions(sw, before);
    }

    /// <summary>Keeps the interruption records in step with a new topology.</summary>
    /// <param name="cause">Apparatus outside this model that caused the change.</param>
    private void Interruptions(int sw, Topology before, string? cause = null)
    {
        RefreshIslanded();
        foreach (var b in Model.Buses)
        {
            var live = Supplied(b.Index);
            if (!live && _outSince[b.Index] is null)
            {
                _outSince[b.Index] = _now;
                ProductionStopped(b.Index);
            }
            else if (live && _outSince[b.Index] is { } since)
            {
                _pvReturns[b.Index] = _now + PlantStudy.ReturnDelay;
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
        TrackOutages(sw, before, cause);
    }

    /// <summary>Everything that may contain a fault, including what has just tripped and is not examined yet.</summary>
    private HashSet<int> FaultNodes()
    {
        var nodes = _faults.SelectMany(f => f.Nodes).ToHashSet();
        foreach (var sw in Undecided()) nodes.UnionWith(Topology.Flood(Model, _closed, [Model.BranchNode(Model.Switches[sw].Branch)]));
        return nodes;
    }

    // ---- operator commands -------------------------------------------------------------------

    /// <param name="sw">Number of the switch in either network.</param>
    public SwitchPreview Preview(int sw, bool close)
    {
        if (Model.IsSupplySwitch(sw)) return PreviewSupply(sw - Model.Switches.Count, close);
        lock (_gate)
        {
            var reason = Interlock.Check(Model, _closed, _tags, FaultNodes(), sw, close, _available) ?? Obstacle(sw);
            if (reason is null && RunningAt(Ends(sw)) is { } plan) reason = PlanRunning + At(plan);
            if (reason is null && _jobs.Any(j => j.Switch == sw)) reason = L("Ekipa je već upućena na ovaj aparat");
            if (reason is not null) return new SwitchPreview(false, reason, 0, 0);
            var after = (bool[])_closed.Clone();
            after[sw] = close;
            var topology = _topology.After(Model, after, sw, _sources);
            var lost = Model.Buses.Where(b => _topology.IsLive(b.Index) && !topology.IsLive(b.Index)).Sum(b => b.Customers);
            var gained = Model.Buses.Where(b => !_topology.IsLive(b.Index) && topology.IsLive(b.Index)).Sum(b => b.Customers);
            return new SwitchPreview(true, null, lost, gained, ProtectionWarning(topology, sw, close));
        }
    }

    /// <summary>Operates a remote switch at once, or sends a crew to a manual one.</summary>
    /// <param name="sw">Number of the switch in either network.</param>
    public CommandResult Operate(int sw, bool close, string user) => Model.IsSupplySwitch(sw) ? OperateSupply(sw - Model.Switches.Count, close, user) : Command(() =>
    {
        var s = Model.Switches[sw];
        var preview = Preview(sw, close);
        if (!preview.Allowed)
        {
            Log(user, L($"Odbijena komanda za {s.Id}: {preview.Reason}"), Severity.Warning);
            return new CommandResult(false, preview.Reason!);
        }
        if (preview.Warning is { } warning) Log(user, L($"Komanda za {s.Id} je zadata uz upozorenje. {warning}"), Severity.Warning);
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Proposed && AreaOf(p).Intersect(Ends(sw)).Any()).ToList()) EndPlan(plan, PlanStatus.Dismissed);
        if (IsLive)
        {
            var remote = Commandable(sw);
            if (remote) Issue(sw, close, user);
            else SendCrew(sw, close, user);
            return new CommandResult(true, remote ? L($"Komanda za {s.Id} je poslata, čeka se potvrda položaja") : L($"Ekipa je poslata do {s.Id}"));
        }
        if (DriveFails(sw))
        {
            Log(user, L($"Komanda za {s.Id} nije izvršena, aparat ne odgovara"), Severity.Warning);
            return new CommandResult(false, L($"{s.Id} nije izvršio komandu. Njime sada upravlja samo ekipa."));
        }
        if (Commandable(sw))
        {
            SetSwitch(sw, close);
            Log(user, L($"{s.Id} {(close ? L("uključen") : L("isključen"))} daljinski"), Severity.Info);
            return new CommandResult(true, L($"{s.Id} je {(close ? L("uključen") : L("isključen"))}"));
        }

        var job = new CrewJob(_nextId++, sw, close, _now + SwitchingPlanner.CrewTravel, user);
        _jobs.Add(job);
        Log(user, L($"Ekipa upućena da {(close ? L("uključi") : L("isključi"))} {s.Id}"), Severity.Info);
        Schedule(SwitchingPlanner.CrewTravel, TaskKind.CrewJob, job.Id);
        return new CommandResult(true, L($"Ekipa je upućena na {s.Id}"));
    });

    private void RunCrewJob(int id)
    {
        if (_jobs.Find(j => j.Id == id) is not { } job) return;
        _jobs.Remove(job);
        // The network may have changed while the crew was travelling.
        var reason = Interlock.Check(Model, _closed, _tags, FaultNodes(), job.Switch, job.Close, _available)
            ?? (RunningAt(Ends(job.Switch)) is { } plan ? PlanRunning + At(plan) : null);
        if (reason is not null)
        {
            Log("Ekipa", L($"Manipulacija nije izvršena: {reason}"), Severity.Warning);
            return;
        }
        SetSwitch(job.Switch, job.Close);
        Log("Ekipa", L($"{Model.Switches[job.Switch].Id} {(job.Close ? L("uključen") : L("isključen"))} ručno"), Severity.Info);
    }

    /// <param name="sw">Number of the switch in either network.</param>
    public CommandResult SetTag(int sw, string? tag, string user) => Command(() =>
    {
        if (Model.IsSupplySwitch(sw)) return TagSupply(sw - Model.Switches.Count, tag, user);
        if (_tagOrders[sw] is var order and not 0) return new CommandResult(false, L($"Zabrana pripada nalogu {order} i ukida se iz tog naloga"));
        _tags[sw] = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        Touch(Ends(sw));
        var id = Model.Switches[sw].Id;
        Log(user, _tags[sw] is null ? L($"Uklonjena zabrana manipulacije na {id}") : L($"Zabrana manipulacije na {id}: {_tags[sw]}"), Severity.Info);
        return new CommandResult(true, _tags[sw] is null ? L("Zabrana je uklonjena") : L("Zabrana je postavljena"));
    });

    private static CommandResult NoRegulator => new(false, L("Regulator transformatora nije povezan sa sistemom"));

    public CommandResult SetTapManual(int substation, bool manual, string user) => Command(() =>
    {
        if (IsLive) return NoRegulator;
        _tapManual[substation] = manual;
        Log(user, L($"{Model.Substations[substation].Name}: regulacija napona {(manual ? L("ručno") : L("automatski"))}"), Severity.Info);
        return new CommandResult(true, manual ? L("Ručna regulacija") : L("Automatska regulacija"));
    });

    public CommandResult MoveTap(int substation, int step, string user) => Command(() =>
    {
        if (IsLive) return NoRegulator;
        var name = Model.Substations[substation].Name;
        if (!_tapManual[substation]) return new CommandResult(false, L("Regulacija je automatska"));
        var next = _taps[substation] + Math.Sign(step);
        if (Math.Abs(next) > PowerFlow.MaxTap) return new CommandResult(false, L("Regulator je u krajnjem položaju"));
        _taps[substation] = next;
        _unsolved?.Add(substation);
        Log(user, L($"{name}: regulator u položaju {next:+0;-0;0}"), Severity.Info);
        return new CommandResult(true, L($"Položaj {next:+0;-0;0}"));
    });

    public CommandResult Acknowledge(string? key, string user) => Command(() =>
    {
        var count = 0;
        foreach (var alarm in _alarms.Values.Where(a => !a.Acknowledged && (key is null || a.Key == key)).ToList())
        {
            _alarms[alarm.Key] = alarm with { Acknowledged = true };
            count++;
        }
        if (count > 0) Log(user, L($"Potvrđeno alarma: {count}"), Severity.Info);
        return new CommandResult(true, L($"Potvrđeno: {count}"));
    });

    public CommandResult SetAutoFlisr(bool auto, string user) => Command(() =>
    {
        if (_training is not null) return new CommandResult(false, L("U vežbi FLISR samo predlaže, a odlučuje dispečer"));
        if (auto && _field is { Control: false }) return new CommandResult(false, ControlOff);
        if (auto && _rollout?.AutomaticRefusal is { } refusal) return new CommandResult(false, refusal);
        _auto = auto;
        Log(user, L($"FLISR režim: {(auto ? L("automatski") : L("savetodavni"))}"), Severity.Info);
        return new CommandResult(true, L("Režim je promenjen"));
    });

    public CommandResult SetClock(bool running, int speed, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, L("U radu sa opremom vreme je stvarno"));
        _running = running;
        _speed = Math.Clamp(speed, 1, 600);
        Log(user, running ? L($"Brzina simulacije {_speed}×") : L("Simulacija pauzirana"), Severity.Info);
        return new CommandResult(true, "");
    });

    private static string NewFault => L("pojavio se novi kvar");

    // ---- faults ------------------------------------------------------------------------------

    /// <summary>Simulates a permanent short circuit on a live cable.</summary>
    public CommandResult InjectFault(int branch, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, L("U radu sa opremom kvar ne može da se simulira"));
        var node = Model.BranchNode(branch);
        if (!_topology.IsLive(node)) return new CommandResult(false, L("Deonica nije pod naponom"));

        // Who does the exercise reads the same journal.
        if (_training is null) Log(user, L($"Simuliran kvar na deonici {Model.Branches[branch].Id}"), Severity.Info);
        var path = _topology.PathToSource(Model, node).ToList();
        var breaker = path.First(sw => Model.Switches[sw].Kind == SwitchKind.CircuitBreaker);
        var indicators = path.Where(sw => sw == breaker || Reports(sw)).ToList();
        // A silent station has not seen that the current did not pass. It has not seen anything.
        bool Reports(int sw) => Model.Switches[sw].Remote && _training?.Silent[sw] != true;
        var zone = SwitchingPlanner.Locate(Model, _closed, _topology, indicators, Reports);
        var fault = new Fault(_nextId++, branch, _now, breaker, indicators, zone, FaultStage.Suspected) { Entry = SwitchingPlanner.Entry(Model, _topology, indicators) };
        _faults.Add(fault);
        NotePassage(fault.Id, path.TakeWhile(sw => sw != breaker).Append(breaker));
        SetSwitch(breaker, false);
        Log("Zaštita", L($"Ispad prekidača {Model.Switches[breaker].Id}, prolazak struje kvara na {indicators.Count} indikatora"), Severity.Critical);
        Schedule(FaultLocatingTime, TaskKind.LocateFault, fault.Id);
        PlanAfterFault(fault, NewFault, execute: true);
        return new CommandResult(true, L("Kvar je simuliran"));
    });

    private void LocateFault(int id)
    {
        var i = _faults.FindIndex(f => f.Id == id);
        if (i < 0) return;
        Forget(_faults[i].Nodes);
        _faults[i] = _faults[i] with
        {
            Stage = FaultStage.Located,
            Nodes = Model.SolidSection(Model.BranchNode(_faults[i].Branch)),
        };
        Touch(_faults[i].Nodes);
        NoteFaultPlace(_faults[i]);
        Log("Ekipa", L($"Kvar lociran na deonici {Model.Branches[_faults[i].Branch].Id}"), Severity.Warning);
        TryStartRepairs();
        // Crews are involved from here on, so this plan always waits for the operator.
        Ask(PlanKind.ManualRestoration, _faults[i], execute: false);
        CalculatePlans();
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
            Log("Ekipa", L($"Deonica {cable.Id} izolovana, popravka počela"), Severity.Info);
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
        Log("Ekipa", L($"Popravka deonice {Model.Branches[fault.Branch].Id} završena"), Severity.Info);
        PlanAfterRepair(fault);
    }

    // ---- alarms, history ---------------------------------------------------------------------

    private void UpdateAlarms()
    {
        var current = new Dictionary<string, (Severity Severity, string Text)>();

        foreach (var f in _faults)
            current[$"fault:{f.Id}"] = (Severity.Critical,
                L($"Ispad {Model.Switches[f.TrippedBreaker].Id}: {(f.Located ? L($"kvar na deonici {Model.Branches[f.Branch].Id}") : L($"kvar u zoni {ZoneText(f)}"))}"));

        var deadStations = Model.Buses.Where(b => !b.IsSource && !_topology.IsLive(b.Index)).ToList();
        if (deadStations.Count > 0)
            current["outage"] = (Severity.Critical, L($"Bez napona: {deadStations.Count} TS, {deadStations.Sum(b => b.Customers)} potrošača"));

        foreach (var s in Model.Switches.Where(s => _tagOrders[s.Index] != 0 && _closed[s.Index]))
            current[$"work:{s.Id}"] = (Severity.Critical, L($"{s.Id} je uključen, a pod zabranom je zbog naloga {_tagOrders[s.Index]}. Upozori ekipu."));
        LiveAlarms(current);
        TrainingAlarms(current);
        SupplyAlarms(current);
        PlantAlarms(current);
        ProtectionAlarms(current);
        ExpectedAlarms(current);
        StuckAlarms(current);
        StudyAlarms(current);
        EarthAlarms(current);
        OutsideAlarms(current);
        IslandAlarms(current);
        ThermalAlarms(current);
        StationThermalAlarms(current);
        IslandReturnAlarms(current);
        // Nearly everything is far from the limits, and then not even its name is needed.
        foreach (var br in Model.Branches)
            if ((_field?.CurrentA[br.Index] ?? _flow.CurrentA[br.Index]) / br.Cable.AmpacityA * 100 is >= 77 and var load)
                Limit($"load:{br.Id}", load, 80, 100, 3, L($"Opterećenje deonice {br.Id}"));
        foreach (var s in Model.Substations)
            Limit($"trafo:{s.Index}", _flow.SubstationLoadingPercent[s.Index], 80, 100, 3, L($"Opterećenje transformatora {s.Name}"));
        foreach (var b in Model.Buses.Where(b => !double.IsNaN(_flow.VoltagePu[b.Index])))
        {
            var voltage = _field?.BusKv[b.Index] / Model.Kv(b.Index) ?? _flow.VoltagePu[b.Index];
            if (Math.Abs(voltage - 1) * 100 is >= 4.7 and var deviation)
                Limit($"volt:{b.Id}", deviation, 5, 10, 0.3, L($"{(voltage < 1 ? L("Nizak") : L("Visok"))} napon {b.Id}: odstupanje"));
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
            Log("Alarm", L($"Prestao: {alarm.Text}"), Severity.Info);
        }
        // An alarm leaves the list only when its cause is gone and somebody has seen it.
        foreach (var alarm in _alarms.Values.Where(a => !a.Active && a.Acknowledged).ToList()) _alarms.Remove(alarm.Key);

        void Limit(string key, double value, double warning, double critical, double hysteresis, string text) =>
            LimitAlarm(current, key, value, warning, critical, hysteresis, text);
    }

    private void LimitAlarm(Dictionary<string, (Severity Severity, string Text)> current, string key, double value, double warning, double critical, double hysteresis, string text)
    {
        var active = _alarms.TryGetValue(key, out var a) && a.Active;
        if (value < warning - (active ? hysteresis : 0)) return;
        var stillCritical = active && a!.Severity == Severity.Critical && value >= critical - hysteresis;
        current[key] = (value >= critical || stillCritical ? Severity.Critical : Severity.Warning, $"{text} {value:0.0}%");
    }

    private string ZoneText(Fault f)
    {
        var cables = f.Nodes.Where(Model.IsBranchNode).Select(n => Model.Branches[Model.BranchOfNode(n)].Id).ToList();
        return string.Join(", ", cables.Take(6)) + (cables.Count > 6 ? L($" i još {cables.Count - 6} deonica") : "");
    }

    private void RecordHistory()
    {
        if (_now - _lastHistory < HistoryInterval) return;
        _lastHistory = _now;
        var point = new HistoryPoint(_now, Served(_demand), Served(_pv), _flow.SubstationKw.Sum(), _flow.LossesKw,
            _flow.MinVoltagePu, _flow.MaxVoltagePu, (double[])_flow.FeederKw.Clone()) { FeederLossesKw = FeederLosses() };
        RecordLoad();
        _history.Add(point);
        _unsavedHistory.Add(point);
        _history.RemoveAll(p => p.Time < _now - HistoryWindow);
    }

    /// <summary>I²R of every cable, by the feeder it belongs to now.</summary>
    private double[] FeederLosses()
    {
        var losses = new double[Model.Feeders.Count];
        foreach (var b in Model.Branches)
            if (_topology.NodeFeeder[Model.BranchNode(b.Index)] is >= 0 and var f && _flow.CurrentA[b.Index] is var amps && double.IsFinite(amps))
                losses[f] += 3 * amps * amps * b.Cable.ROhmPerKm * b.LengthKm / 1000;
        return losses;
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
            if (_retired) return new CommandResult(false, L("Mreža je upravo zamenjena. Stranica se ponovo učitava."));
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
        [.. _faults], [.. _plans], [.. _jobs],
        [.. _alarms.Values.OrderByDescending(a => a.Active).ThenByDescending(a => a.Severity).ThenByDescending(a => a.RaisedAt)],
        [.. _events], [.. _history], BuildReliability(), Model.Buses.Where(b => !Supplied(b.Index)).Sum(b => b.Customers),
        _closed.AsSpan().SequenceEqual(Model.NormalPositions)) { Live = BuildLiveStatus(), Outages = OutagesWithEnergy(), TagOrders = [.. _tagOrders], Plants = PlantStates(), Expected = ExpectedNow(),
            PlansPending = _requests.Count(r => !r.Waiting), Training = _training?.Status, CapacitorsOff = (bool[])_capOff.Clone(),
            Supply = BuildSupplyView(), Islanded = IslandedBuses(), FaultPlaces = FaultPlaces() };
}
