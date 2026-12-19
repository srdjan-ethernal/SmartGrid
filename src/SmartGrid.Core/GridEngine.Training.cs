namespace SmartGrid.Core;

/// <summary>What is different on the screens of an exercise.</summary>
/// <param name="Advice">The system proposes plans. Without it the trainee has to find every step alone.</param>
/// <param name="NoRemote">Switches that are remote by design, but only a crew can operate them now.</param>
public sealed record TrainingStatus(bool Advice, IReadOnlySet<int> NoRemote);

// An exercise for dispatchers. It has an engine of its own, so nothing here can reach the equipment or the real network.
public sealed partial class GridEngine
{
    private sealed class TrainingState(GridModel model, bool advice, double load)
    {
        public readonly bool Advice = advice;
        public readonly double[] Load = [.. Enumerable.Repeat(load, model.Buses.Count)];
        /// <summary>Will not obey. Nobody knows until a command is tried.</summary>
        public readonly bool[] Broken = new bool[model.Switches.Count];
        /// <summary>Known to have no remote control.</summary>
        public readonly bool[] Lost = new bool[model.Switches.Count];
        /// <summary>Sends no signals either, so it cannot help to find a fault.</summary>
        public readonly bool[] Silent = new bool[model.Switches.Count];
        public readonly Dictionary<string, string> Alarms = [];
        public TrainingStatus Status = new(advice, new HashSet<int>());
    }

    private static string NoAdvice => L("U ovoj vežbi sistem ne predlaže planove. Manipulacije biraš sam.");
    private TrainingState? _training;

    /// <summary>Turns a new simulation into an exercise. There is no way back, and no state of it is ever saved.</summary>
    /// <param name="automatic">FLISR works alone, which shows what the system would have done without people.</param>
    /// <param name="load">Demand compared with an ordinary day.</param>
    public void BeginTraining(bool advice, bool automatic, double load)
    {
        if (IsLive) throw new InvalidOperationException("An exercise cannot use an engine that is connected to equipment.");
        lock (_gate)
        {
            _training = new(Model, advice || automatic, load);
            (_auto, _speed) = (automatic, 1);
            UpdateInjections();
            _flow = VoltageRegulator.SolveSettled(Model, _topology, NetLoads(), _taps);
            for (var i = 0; i < 3 && SolveSupply(); i++) _flow = VoltageRegulator.SolveSettled(Model, _topology, NetLoads(), _taps);
            _unsavedEvents.Clear();
            _events.Clear();
            Log(System, L("Početak vežbe, mreža u osnovnom uklopnom stanju"), Severity.Info);
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    /// <summary>Entries made since the last call. An exercise keeps its own record and nothing waits for the database.</summary>
    public IReadOnlyList<GridEvent> TakeTrainingLog()
    {
        lock (_gate)
        {
            if (_training is null) throw new InvalidOperationException("This engine does not run an exercise.");
            GridEvent[] entries = [.. _unsavedEvents];
            _unsavedEvents.Clear();
            _unsavedHistory.Clear();
            _unsavedLoad.Clear();
            _unsavedOutages.Clear();
            _unsavedCurtailments.Clear();
            return entries;
        }
    }

    /// <summary>From now on the switch does not obey remote commands. It stays secret until somebody tries.</summary>
    public void BreakDrive(int sw) => Disturb(training => training.Broken[sw] = true);

    /// <summary>The station stops answering, and everybody can see that.</summary>
    public void LoseLink(int bus) => Disturb(training =>
    {
        var station = Model.Buses[bus].Id;
        var switches = Model.SwitchesAt(bus).Where(sw => Model.Switches[sw].Remote).ToList();
        foreach (var sw in switches) training.Silent[sw] = true;
        LoseRemote(training, switches, $"link:{station}", L($"Nema veze sa stanicom {station}, aparatima u njoj upravlja samo ekipa"));
    });

    /// <param name="load">Demand compared with an ordinary day.</param>
    public void SetTrainingLoad(double load) => Disturb(training =>
    {
        Array.Fill(training.Load, load);
        UpdateInjections();
    });

    private void Disturb(Action<TrainingState> change)
    {
        lock (_gate)
        {
            if (_training is not { } training) throw new InvalidOperationException("This engine does not run an exercise.");
            _revision++;
            change(training);
            Recalculate();
            UpdateAlarms();
            CalculatePlans();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    /// <summary>The command was given and nothing has moved.</summary>
    private bool DriveFails(int sw)
    {
        if (_training is not { } training || !training.Broken[sw] || training.Lost[sw] || !Model.Switches[sw].Remote) return false;
        var id = Model.Switches[sw].Id;
        LoseRemote(training, [sw], $"drive:{id}", L($"{id} ne izvršava daljinske komande, upravlja samo ekipa"));
        return true;
    }

    private void LoseRemote(TrainingState training, IReadOnlyCollection<int> switches, string alarm, string text)
    {
        foreach (var sw in switches) training.Lost[sw] = true;
        training.Alarms[alarm] = text;
        var lost = Enumerable.Range(0, training.Lost.Length).Where(sw => training.Lost[sw]).ToHashSet();
        training.Status = training.Status with { NoRemote = lost };
        _plannerModel = Model.WithSwitches([.. Model.Switches.Select(s => lost.Contains(s.Index) ? s with { Remote = false } : s)]);

        // Plans that counted on these switches are not possible any more. A new one sends a crew, or goes another way.
        foreach (var plan in _plans.Where(p => p.IsActive && p.Steps.Any(s => s.Status == StepStatus.Pending && switches.Contains(s.Switch))).ToList())
        {
            var executing = plan.Status == PlanStatus.Executing;
            var steps = plan.Steps.Select(s => executing && s.Status == StepStatus.Pending && switches.Contains(s.Switch) ? s with { Status = StepStatus.Failed } : s).ToArray();
            EndPlan(plan with { Steps = steps }, executing ? PlanStatus.Aborted : PlanStatus.Dismissed);
            if (executing) Log(Flisr, L($"Plan prekinut{At(plan)}: {text}"), Severity.Critical);
            if (plan.Kind is PlanKind.ReturnToNormal or PlanKind.Relief) { Ask(plan.Kind, plan.Core[0], execute: false); continue; }
            foreach (var fault in _faults.Where(f => f.Nodes.Overlaps(plan.Core))) Ask(plan.Kind, fault, execute: plan.Kind == PlanKind.Restoration);
        }
        CalculatePlans();
    }

    private void TrainingAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (_training is not { } training) return;
        foreach (var (key, text) in training.Alarms) current[key] = (Severity.Warning, text);
    }
}
