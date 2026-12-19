namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>Busbar voltage the optimization set per substation; NaN where the usual one holds. Null when none was set.</summary>
    private double[]? _vvoTargets;
    private VoltVarGoal? _vvoAuto, _vvoGoal;
    private DateTime? _vvoAt;

    /// <summary>Null when the optimization only advises.</summary>
    public VoltVarGoal? VoltVarAuto { get { lock (_gate) return _vvoAuto; } }

    /// <summary>The goal of the voltages set now; null when every substation has the usual one.</summary>
    public VoltVarGoal? VoltVarHeld { get { lock (_gate) return _vvoTargets is null ? null : _vvoGoal ?? Core.VoltVarGoal.Demand; } }

    /// <summary>When the optimization last changed the voltage, in network time.</summary>
    public DateTime? VoltVarAppliedAt { get { lock (_gate) return _vvoAt; } }

    /// <summary>The busbar voltage the optimization set, or null where the usual one holds.</summary>
    public double? VoltVarTarget(int substation)
    {
        lock (_gate) return _vvoTargets is { } t && !double.IsNaN(t[substation]) ? t[substation] : null;
    }

    /// <summary>Advice for the voltage and the capacitor banks in the present state, see <see cref="VoltVarOptimization"/>.</summary>
    public VoltVarPlan OptimizeVoltVar(VoltVarGoal goal)
    {
        bool[] closed, manual;
        int[]? sources;
        int[] taps;
        BusLoads loads;
        DateTime now;
        lock (_gate) (closed, sources, loads, taps, manual, now) = ((bool[])_closed.Clone(), _sources, NetLoads(), (int[])_taps.Clone(), (bool[])_tapManual.Clone(), _now);
        return VoltVarOptimization.Optimize(Model, Topology.Trace(Model, closed, sources), loads, taps, manual, goal, now);
    }

    /// <summary>
    /// Sets the regulators and switches the banks as the plan says. Only in a simulation: the system has no connection
    /// to the regulators and the banks yet, so in work with equipment the plan is advice.
    /// </summary>
    public CommandResult ApplyVoltVar(VoltVarPlan plan, string user) => Command(() => Apply(plan, user));

    private CommandResult Apply(VoltVarPlan plan, string user)
    {
        if (IsLive) return new CommandResult(false, L("Regulatori i baterije nisu povezani sa sistemom: plan se izvršava na licu mesta."));
        var changed = 0;
        foreach (var step in plan.Changes)
        {
            if (step.Substation >= Model.Substations.Count || Model.Substations[step.Substation].Name != step.Name) continue;
            foreach (var c in step.Capacitors)
            {
                if (c.Capacitor >= Model.Capacitors.Count || Model.Capacitors[c.Capacitor].Id != c.Id || !Model.Capacitors[c.Capacitor].Switched) continue;
                _capOff[c.Capacitor] = !c.On;
            }
            _taps[step.Substation] = step.Tap;
            if (!_tapManual[step.Substation])
            {
                _vvoTargets ??= [.. Model.Substations.Select(_ => double.NaN)];
                _vvoTargets[step.Substation] = step.Target;
            }
            _unsolved?.Add(step.Substation);
            changed++;
            var banks = step.Capacitors.Count == 0 ? "" : ", " + string.Join(", ", step.Capacitors.Select(c => L($"baterija {c.Id} {(c.On ? L("uključena") : L("isključena"))}")));
            Log(user, L($"{step.Name}: Volt/VAR, napon na sabirnicama {step.Target:0.000} (regulator {step.Tap:+0;-0;0}){banks}"), Severity.Info);
        }
        if (changed == 0) return new CommandResult(true, L("Ništa ne treba menjati."));
        (_vvoAt, _vvoGoal) = (_now, plan.Goal);
        return new CommandResult(true, L($"Promenjeno napojnih stanica: {changed}. Procena uštede {plan.SavingKw:N1} kW."));
    }

    /// <summary>Null switches the automatic optimization off; the voltages it set stay until <see cref="ResetVoltVar"/>.</summary>
    public CommandResult SetVoltVarAuto(VoltVarGoal? goal, string user) => Command(() =>
    {
        if (goal is not null && IsLive) return new CommandResult(false, L("U radu sa opremom optimizacija samo predlaže."));
        if (goal == _vvoAuto) return new CommandResult(true, VoltVarText(goal));
        _vvoAuto = goal;
        Log(user, L($"Volt/VAR optimizacija: {VoltVarText(goal)}"), Severity.Info);
        return new CommandResult(true, VoltVarText(goal));
    });

    /// <summary>Gives every substation back the usual busbar voltage.</summary>
    public CommandResult ResetVoltVar(string user) => Command(() =>
    {
        if (_vvoTargets is null) return new CommandResult(true, L("Svuda je uobičajeni napon."));
        _vvoTargets = null;
        (_vvoAuto, _vvoAt, _vvoGoal) = (null, null, null);
        _unsolved = null;
        Log(user, L($"Volt/VAR optimizacija isključena, napon na sabirnicama opet {VoltageRegulator.TargetPu:0.000}"), Severity.Info);
        return new CommandResult(true, L("Vraćen je uobičajeni napon. Baterije ostaju kako jesu."));
    });

    public static string VoltVarText(VoltVarGoal? goal) => goal switch
    {
        VoltVarGoal.Losses => L("sistem sam podešava napon za najmanje gubitke"),
        VoltVarGoal.Demand => L("sistem sam spušta napon da potrošači troše manje"),
        _ => L("sistem samo predlaže"),
    };

    /// <summary>Targets of the optimization for the regulators, or null when it set none.</summary>
    private double[]? VoltVarTargets() => _vvoTargets is null ? null
        : [.. _vvoTargets.Select(t => double.IsNaN(t) ? VoltageRegulator.TargetPu : t)];

    private EngineState WithVoltVar(EngineState state) => state with
    {
        VoltVarAuto = _vvoAuto,
        VoltVarGoal = _vvoGoal,
        VoltVarAt = _vvoAt,
        VoltVarTargets = _vvoTargets is null ? null
            : Model.Substations.Where(s => !double.IsNaN(_vvoTargets[s.Index])).ToDictionary(s => s.Name, s => _vvoTargets[s.Index]),
    };

    private void LoadVoltVar(EngineState state)
    {
        (_vvoAuto, _vvoAt, _vvoGoal) = (state.VoltVarAuto, state.VoltVarAt, state.VoltVarGoal);
        if (state.VoltVarTargets is not { Count: > 0 } targets) return;
        _vvoTargets = [.. Model.Substations.Select(s => targets.TryGetValue(s.Name, out var t) ? t : double.NaN)];
        if (_vvoTargets.All(double.IsNaN)) _vvoTargets = null;
    }
}
