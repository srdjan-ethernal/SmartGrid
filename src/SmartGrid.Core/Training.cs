namespace SmartGrid.Core;

public enum TrainingEventKind
{
    /// <summary>A permanent short circuit on a section.</summary>
    Fault,
    /// <summary>A remote switch that will not obey. Nobody is told until a command fails.</summary>
    DriveFails,
    /// <summary>A station that stops answering. Everybody sees it.</summary>
    LinkLost,
    /// <summary>Demand in percent of an ordinary day.</summary>
    Load,
    /// <summary>A customer calls. The trainee decides whether the outage is already known.</summary>
    Call,
}

/// <param name="Minute">Grid time since the beginning of the exercise.</param>
/// <param name="Element">Identifier of a section, a switch or a station, depending on the kind.</param>
/// <param name="Percent">Only for <see cref="TrainingEventKind.Load"/>.</param>
/// <param name="Text">What the customer says.</param>
public sealed record TrainingEvent(double Minute, TrainingEventKind Kind, string Element = "", double Percent = 0, string Text = "")
{
    /// <summary>Why it cannot happen in this network, null when it can.</summary>
    public string? Refusal(GridModel model)
    {
        if (!double.IsFinite(Minute) || Minute < 0) return L("Vreme događaja nije ispravno.");
        if (Kind == TrainingEventKind.Load)
            return Percent is >= TrainingScenario.MinLoad and <= TrainingScenario.MaxLoad ? null : L($"Opterećenje mora da bude od {TrainingScenario.MinLoad} do {TrainingScenario.MaxLoad}%.");
        var element = GridElement.Find(model, Element);
        return Kind switch
        {
            TrainingEventKind.Fault => element is { Kind: ElementKind.Section } section && !model.Branches[section.Index].Coupler ? null : L($"Deonica „{Element}“ ne postoji u mreži."),
            TrainingEventKind.DriveFails => element is { Kind: ElementKind.Switch } sw && model.Switches[sw.Index].Remote ? null : L($"„{Element}“ nije aparat sa daljinskim upravljanjem."),
            TrainingEventKind.LinkLost => element is { Kind: ElementKind.Station } station && !model.Buses[station.Index].IsSource && model.SwitchesAt(station.Index).Any(s => model.Switches[s].Remote)
                ? null : L($"„{Element}“ nije stanica sa daljinskim upravljanjem."),
            _ => element is { Kind: ElementKind.Station } called && !model.Buses[called.Index].IsSource ? null : L($"Stanica „{Element}“ ne postoji u mreži."),
        };
    }

    public string Describe() => Kind switch
    {
        TrainingEventKind.Fault => L($"Kvar na deonici {Element}"),
        TrainingEventKind.DriveFails => L($"{Element} ne izvršava komande"),
        TrainingEventKind.LinkLost => L($"Prekid veze sa stanicom {Element}"),
        TrainingEventKind.Load => L($"Opterećenje {Percent:0}%"),
        _ => L($"Poziv iz stanice {Element}"),
    };
}

/// <param name="Goal">Everything the trainee is told in advance. The events stay hidden until the end.</param>
/// <param name="Start">Grid time, which decides about the load and the sun.</param>
/// <param name="Minutes">The exercise ends by itself after this much grid time.</param>
/// <param name="Percent">Demand compared with an ordinary day.</param>
/// <param name="Advice">The system proposes plans.</param>
public sealed record TrainingScenario(string Name, string Goal, DateTime Start, int Minutes, double Percent, bool Advice, IReadOnlyList<TrainingEvent> Events)
{
    /// <summary>Every station has a fault indicator that the trainee sees, and FLISR uses them as in a network with sensors.</summary>
    public bool Indicators { get; init; }

    public const int MinMinutes = 15, MaxMinutes = 12 * 60, MinLoad = 30, MaxLoad = 200, MaxEvents = 30;

    public IReadOnlyList<string> Problems(GridModel model)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) problems.Add(L("Upiši naziv vežbe."));
        if (Minutes is < MinMinutes or > MaxMinutes) problems.Add(L($"Vežba traje od {MinMinutes} do {MaxMinutes} minuta."));
        if (Percent is not (>= MinLoad and <= MaxLoad)) problems.Add(L($"Opterećenje mora da bude od {MinLoad} do {MaxLoad}%."));
        if (Events.Count == 0) problems.Add(L("Dodaj bar jedan događaj."));
        if (Events.Count > MaxEvents) problems.Add(L($"Vežba može da ima najviše {MaxEvents} događaja."));
        problems.AddRange(Events.Select(e => e.Refusal(model)).OfType<string>());
        if (Events.Any(e => e.Minute >= Minutes)) problems.Add(L("Svaki događaj mora da bude pre kraja vežbe."));
        return [.. problems.Distinct()];
    }
}

public enum TrainingAnswer { KnownOutage, LocalFault }

/// <param name="Dark">The station had no supply when the customer called.</param>
public sealed record TrainingCall(int Id, DateTime At, string Station, string Text, bool Dark, TrainingAnswer? Answer = null, DateTime? AnsweredAt = null)
{
    public bool IsRight => Answer == (Dark ? TrainingAnswer.KnownOutage : TrainingAnswer.LocalFault);
}

/// <param name="Planned">False when the instructor added it during the exercise.</param>
/// <param name="Refusal">Why it did not happen, for example because the section had no voltage.</param>
public sealed record TrainingHappening(TrainingEvent Event, DateTime At, bool Planned, string? Refusal);

/// <param name="Id">As in <see cref="Fault"/>.</param>
/// <param name="FirstAction">When the trainee first did something about the network after it.</param>
/// <param name="Repaired">Grid time that people have worked on it.</param>
/// <param name="Secured">All switches around it carried a ban while people worked there.</param>
public sealed record TrainingFault(int Id, int Branch, DateTime At, int Customers, DateTime? FirstAction = null, TimeSpan Repaired = default, bool Secured = false);

public sealed record TrainingSample(DateTime Time, int CustomersOut);

/// <summary>What one way of dealing with the events has led to, whether by a person or by the system alone.</summary>
/// <param name="CustomerMinutes">Interruptions longer than three minutes, as in the reports.</param>
/// <param name="OutAtEnd">Customers without supply at the end.</param>
/// <param name="Over">Time with a load or a voltage beyond the critical limit.</param>
public sealed record TrainingCourse(double CustomerMinutes, int OutAtEnd, TimeSpan Over, IReadOnlyList<TrainingSample> Samples);

/// <summary>The whole record of an exercise. Plain data, kept as it is.</summary>
/// <param name="Mistakes">Attempts to put voltage on a fault. The interlock has refused every one.</param>
public sealed record TrainingRecord(DateTime Start, DateTime End, DateTime PlannedEnd, int PlannedEvents, IReadOnlyList<TrainingHappening> Happened,
    IReadOnlyList<TrainingFault> Faults, IReadOnlyList<TrainingCall> Calls, IReadOnlyList<string> Mistakes, IReadOnlyList<GridEvent> Log,
    TrainingCourse Trainee, TrainingCourse? Reference)
{
    public TimeSpan Rest => PlannedEnd > End ? PlannedEnd - End : default;

    /// <summary>Whoever leaves early is charged for those who would have stayed without supply until the planned end.</summary>
    public double CustomerMinutes => Trainee.CustomerMinutes + Trainee.OutAtEnd * Rest.TotalMinutes;
}

/// <summary>What the screens may read at any time, never changed after it has been published.</summary>
public sealed record TrainingProgress(DateTime Time, int Speed, bool Finished, IReadOnlyList<TrainingCall> Calls, IReadOnlyList<GridEvent> Log,
    IReadOnlyList<TrainingHappening> Happened, int Remaining);

/// <summary>One exercise on a network of its own. Time passes only when <see cref="Advance"/> is called.</summary>
public sealed class TrainingRun
{
    public const int MaxSpeed = 60;
    private const string Crew = "Ekipa";
    private const int LogLength = 3000;
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly string _trainee;
    private readonly List<(TrainingEvent Event, DateTime At, bool Planned)> _waiting;
    private readonly List<TrainingHappening> _happened = [];
    private readonly List<TrainingFault> _faults = [];
    private readonly List<TrainingCall> _calls = [];
    private readonly List<string> _mistakes = [];
    private readonly List<GridEvent> _log = [];
    private readonly List<TrainingSample> _samples = [];
    private readonly int _seed;
    private TimeSpan _over;
    private int _speed = 1;
    private bool _finished;
    private (int Switch, DateTime At) _lastMistake = (-1, default);

    public GridEngine Engine { get; }
    public TrainingScenario Scenario { get; }
    public DateTime PlannedEnd => Scenario.Start.AddMinutes(Scenario.Minutes);
    public TrainingProgress Progress { get; private set; }

    public TrainingRun(GridModel model, TrainingScenario scenario, string trainee, int seed = 1)
    {
        if (scenario.Problems(model) is [var problem, ..]) throw new ArgumentException(problem, nameof(scenario));
        (Scenario, _trainee, _seed) = (scenario, trainee, seed);
        _waiting = [.. scenario.Events.Select(e => (e, scenario.Start.AddMinutes(e.Minute), true)).OrderBy(e => e.Item2)];
        Engine = new GridEngine(model, scenario.Start, seed, warmUp: false);
        Engine.BeginTraining(scenario.Advice, automatic: false, scenario.Percent / 100);
        Collect(TimeSpan.Zero);
        HappenDue();
        Progress = Publish();
    }

    private DateTime Now => Engine.Snapshot.Time;

    /// <summary>Passes real time multiplied by the speed. Returns to normal speed when something happens that people have to see.</summary>
    public void Advance(TimeSpan real)
    {
        lock (_gate)
        {
            var left = real * _speed;
            while (!_finished && left > TimeSpan.Zero)
            {
                var step = left < Step ? left : Step;
                if (_waiting.Count > 0 && _waiting[0].At - Now < step) step = _waiting[0].At - Now;
                if (PlannedEnd - Now < step) step = PlannedEnd - Now;
                if (step > TimeSpan.Zero) Engine.Advance(step);
                left -= step;
                var attention = Collect(step);
                attention |= HappenDue();
                if (Scenario.Indicators) Indicate();
                if (Now >= PlannedEnd) _finished = true;
                if (!attention || _speed == 1) continue;
                _speed = 1;
                break;
            }
            Progress = Publish();
        }
    }

    public CommandResult SetSpeed(int speed)
    {
        lock (_gate)
        {
            if (speed is < 1 or > MaxSpeed) return new(false, L("Brzina nije ispravna"));
            _speed = speed;
            Progress = Publish();
            return new(true, "");
        }
    }

    /// <summary>A command of the trainee, given through the same engine functions as in the real network.</summary>
    public CommandResult Do(Func<GridEngine, string, CommandResult> command)
    {
        lock (_gate)
        {
            if (_finished) return new(false, L("Vežba je završena"));
            var before = Engine.Snapshot;
            var result = command(Engine, _trainee);
            var after = Engine.Snapshot;
            // Looking around and confirming alarms is not yet dealing with the fault.
            if (!before.Closed.AsSpan().SequenceEqual(after.Closed) || after.CrewJobs.Count > before.CrewJobs.Count
                || after.Plans.Any(p => p.Status == PlanStatus.Executing && !before.Plans.Any(b => b.Id == p.Id && b.Status == PlanStatus.Executing)))
                for (var i = 0; i < _faults.Count; i++) _faults[i] = _faults[i] with { FirstAction = _faults[i].FirstAction ?? after.Time };
            Collect(TimeSpan.Zero);
            Progress = Publish();
            return result;
        }
    }

    /// <summary>What the operation would do. The question already shows whether the trainee has understood where the fault is.</summary>
    public SwitchPreview Preview(int sw, bool close, bool asked)
    {
        lock (_gate)
        {
            var preview = Engine.Preview(sw, close);
            if (!asked || _finished || !Interlock.IsOntoFault(preview.Reason)) return preview;
            // The same question again within a minute is an impatient click, not another mistake.
            if (_lastMistake.Switch == sw && Now - _lastMistake.At < Step) return preview;
            _lastMistake = (sw, Now);
            _mistakes.Add($"{Now:HH:mm:ss} {preview.Reason}");
            Engine.Audit(_trainee, L($"Odbijeno: {preview.Reason}"));
            Collect(TimeSpan.Zero);
            Progress = Publish();
            return preview;
        }
    }

    public CommandResult Answer(int call, TrainingAnswer answer)
    {
        lock (_gate)
        {
            var i = _calls.FindIndex(c => c.Id == call);
            if (_finished || i < 0 || _calls[i].Answer is not null) return new(false, L("Na prijavu je već odgovoreno"));
            _calls[i] = _calls[i] with { Answer = answer, AnsweredAt = Now };
            Engine.Audit(_trainee, L($"Prijava iz stanice {_calls[i].Station}: {(answer == TrainingAnswer.KnownOutage ? L("prekid je poznat") : L("kvar u niskom naponu, poslata ekipa"))}"));
            Collect(TimeSpan.Zero);
            Progress = Publish();
            return new(true, L("Odgovor je zabeležen"));
        }
    }

    /// <summary>The instructor adds something at this moment.</summary>
    public CommandResult Inject(TrainingEvent e)
    {
        lock (_gate)
        {
            if (_finished) return new(false, L("Vežba je završena"));
            e = e with { Minute = (Now - Scenario.Start).TotalMinutes };
            if (e.Refusal(Engine.Model) is { } refusal) return new(false, refusal);
            Happen(e, planned: false);
            _speed = 1;
            Progress = Publish();
            return _happened[^1].Refusal is { } reason ? new(false, reason) : new(true, L($"Zadato: {e.Describe()}"));
        }
    }

    /// <summary>Something about the exercise itself, such as a break.</summary>
    public void Note(string text)
    {
        lock (_gate)
        {
            if (_finished) return;
            Engine.Audit("Vežba", text);
            Collect(TimeSpan.Zero);
            Progress = Publish();
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            _finished = true;
            Progress = Publish();
        }
    }

    /// <summary>Takes long in a large network, because the same exercise is calculated once more without people.</summary>
    public TrainingRecord Record(CancellationToken cancel = default)
    {
        TrainingRecord record;
        lock (_gate)
        {
            if (!_finished) throw new InvalidOperationException("The exercise is still running.");
            record = new(Scenario.Start, Now, PlannedEnd, Scenario.Events.Count, [.. _happened], [.. _faults], [.. _calls], [.. _mistakes], [.. _log], Course(), null);
        }
        return record with { Reference = Automatic(record, cancel) };
    }

    private TrainingCourse Course() => new(Engine.Snapshot.Reliability.CustomerMinutes, Engine.Snapshot.CustomersOut, _over, [.. _samples]);

    /// <summary>
    /// The same events at the same moments, but FLISR works alone and every proposal is accepted at once. It always lasts
    /// until the planned end, because leaving in the middle must not look as good as finishing the work.
    /// </summary>
    private TrainingCourse Automatic(TrainingRecord record, CancellationToken cancel)
    {
        var events = record.Happened.Where(h => h.Event.Kind != TrainingEventKind.Call && h.Refusal is null)
            .Select(h => h.Event with { Minute = (h.At - Scenario.Start).TotalMinutes }).ToList();
        var run = new TrainingRun(Engine.Model, Scenario with { Events = [new(0, TrainingEventKind.Load, Percent: Scenario.Percent)], Advice = true }, "Automatika", _seed);
        run._waiting.Clear();
        run._waiting.AddRange(events.Select(e => (e, Scenario.Start.AddMinutes(e.Minute), true)));
        run.Engine.BeginTraining(advice: true, automatic: true, Scenario.Percent / 100);
        while (run.Now < record.PlannedEnd)
        {
            cancel.ThrowIfCancellationRequested();
            var left = record.PlannedEnd - run.Now;
            run.Advance(left < Step ? left : Step);
            foreach (var plan in run.Engine.Snapshot.Plans.Where(p => p.Status == PlanStatus.Proposed).ToList()) run.Do((e, user) => e.ApprovePlan(plan.Id, user));
        }
        return run.Course();
    }

    /// <summary>The indicators of all stations, as the current of the faults has gone through them.</summary>
    private void Indicate()
    {
        var passage = Engine.FaultPassage();
        Engine.SetStationIndicators(Engine.Model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Index, b => (passage.Contains(b.Index), Now)));
    }

    private bool HappenDue()
    {
        var any = false;
        for (; _waiting.Count > 0 && _waiting[0].At <= Now; any = true)
        {
            var (e, _, planned) = _waiting[0];
            _waiting.RemoveAt(0);
            Happen(e, planned);
        }
        return any;
    }

    private void Happen(TrainingEvent e, bool planned)
    {
        var (at, before, model) = (Now, Engine.Snapshot.CustomersOut, Engine.Model);
        string? refusal = null;
        switch (e.Kind)
        {
            case TrainingEventKind.Fault:
                var branch = model.BranchById(GridElement.Find(model, e.Element)!.Id).Index;
                var result = Engine.InjectFault(branch, "Vežba");
                if (!result.Ok) refusal = result.Message;
                else _faults.Add(new(Engine.Snapshot.Faults.Max(f => f.Id), branch, at, Engine.Snapshot.CustomersOut - before));
                break;
            case TrainingEventKind.DriveFails:
                Engine.BreakDrive(GridElement.Find(model, e.Element)!.Index);
                break;
            case TrainingEventKind.LinkLost:
                Engine.LoseLink(GridElement.Find(model, e.Element)!.Index);
                break;
            case TrainingEventKind.Load:
                Engine.SetTrainingLoad(e.Percent / 100);
                break;
            default:
                var bus = model.Buses[GridElement.Find(model, e.Element)!.Index];
                _calls.Add(new(_calls.Count + 1, at, bus.Id, e.Text.Trim() is { Length: > 0 } text ? text : L("Nemam struju."), !Engine.Snapshot.Topology.IsLive(bus.Index)));
                break;
        }
        _happened.Add(new(e, at, planned, refusal));
        Collect(TimeSpan.Zero);
    }

    /// <summary>Follows what has happened since the last time.</summary>
    /// <returns>True when there is something that people have to look at.</returns>
    private bool Collect(TimeSpan passed)
    {
        var s = Engine.Snapshot;
        var entries = Engine.TakeTrainingLog();
        _log.AddRange(entries);
        if (_log.Count > LogLength) _log.RemoveRange(0, _log.Count - LogLength);
        if (_samples.Count == 0 || _samples[^1].CustomersOut != s.CustomersOut || s.Time - _samples[^1].Time >= Step)
        {
            // Two points at one moment draw a step, and more of them would add nothing.
            if (_samples.Count > 1 && _samples[^1].Time == s.Time && _samples[^2].Time == s.Time) _samples.RemoveAt(_samples.Count - 1);
            _samples.Add(new(s.Time, s.CustomersOut));
        }
        if (s.Alarms.Any(a => a is { Active: true, Severity: Severity.Critical } && (a.Key.StartsWith("load:") || a.Key.StartsWith("trafo:") || a.Key.StartsWith("volt:")))) _over += passed;
        foreach (var fault in s.Faults.Where(f => f.Stage == FaultStage.UnderRepair))
        {
            var i = _faults.FindIndex(f => f.Id == fault.Id);
            if (i < 0) continue;
            var around = new GridElement(ElementKind.Section, fault.Branch, "", "").Boundary(Engine.Model);
            _faults[i] = _faults[i] with { Repaired = _faults[i].Repaired + passed, Secured = _faults[i].Secured || around.All(sw => s.Tags[sw] is not null) };
        }
        return entries.Any(e => e.Source != _trainee && (e.Severity != Severity.Info || e.Source == Crew));
    }

    private TrainingProgress Publish() => new(Now, _speed, _finished, [.. _calls], [.. _log], [.. _happened], _waiting.Count);
}
