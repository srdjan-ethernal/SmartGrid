namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    private readonly List<EarthFaultCase> _earth = [];

    public IReadOnlyList<EarthFaultCase> EarthFaults { get { lock (_gate) return [.. _earth]; } }

    /// <summary>Whether the zero-sequence voltage is there now. Null in work with equipment, where only the measurement tells.</summary>
    public bool? EarthVoltage(int id)
    {
        lock (_gate) return _earth.FirstOrDefault(e => e.Id == id) is { Branch: { } b } ? _topology.IsLive(Model.BranchNode(b)) : null;
    }

    /// <summary>The search for one earth fault in the present switching state.</summary>
    public EarthSearch? SearchEarthFault(int id)
    {
        bool[] closed;
        Topology topology;
        EarthFaultCase? fault;
        lock (_gate) (closed, topology, fault) = ((bool[])_closed.Clone(), _topology, _earth.FirstOrDefault(e => e.Id == id));
        return fault is null ? null : EarthFaultLocator.Search(Model, closed, topology, fault);
    }

    /// <summary>
    /// An earth fault in a simulation: nothing trips, the substation sees the zero-sequence voltage, and remotely read
    /// switches report as earth fault indicators whether the fault is behind them.
    /// </summary>
    public CommandResult InjectEarthFault(int branch, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, L("U radu sa opremom zemljospoj ne može da se simulira"));
        var node = Model.BranchNode(branch);
        if (!_topology.IsLive(node)) return new CommandResult(false, L("Deonica nije pod naponom"));
        var substation = _topology.NodeSubstation[node];
        if (_earth.Any(e => e.Open && e.Substation == substation)) return new CommandResult(false, L("U mreži te napojne stanice već se traži zemljospoj"));
        var path = _topology.PathToSource(Model, node).ToHashSet();
        List<EarthIndicator> indicators =
        [
            .. Model.Switches.Where(s => s.Remote && _closed[s.Index] && _topology.NodeSubstation[Model.BranchNode(s.Branch)] == substation && _training?.Silent[s.Index] != true)
                .Select(s => new EarthIndicator(s.Index, path.Contains(s.Index))),
        ];
        if (_training is null) Log(user, L($"Simuliran zemljospoj na deonici {Model.Branches[branch].Id}"), Severity.Info);
        Open(new EarthFaultCase(_nextId++, substation, _now, branch, indicators, []), "Zaštita");
        return new CommandResult(true, L("Zemljospoj je simuliran"));
    });

    /// <summary>In work with equipment the dispatcher enters it when the busbar voltage relay of a substation reacts.</summary>
    public CommandResult ReportEarthFault(int substation, string user) => Command(() =>
    {
        if (substation < 0 || substation >= Model.Substations.Count) return new CommandResult(false, L("Nema te napojne stanice"));
        if (_earth.Any(e => e.Open && e.Substation == substation)) return new CommandResult(false, L("U mreži te napojne stanice već se traži zemljospoj"));
        Open(new EarthFaultCase(_nextId++, substation, _now, null, [], []), user);
        return new CommandResult(true, L("Zemljospoj je upisan. Sledi traženje."));
    });

    private void Open(EarthFaultCase fault, string who)
    {
        _earth.Add(fault);
        Log(who, L($"Zemljospoj u mreži {Model.Substations[fault.Substation].Name}: napon nultog redosleda na sabirnicama"), Severity.Critical);
    }

    /// <summary>
    /// A trial in a simulation: the switch is opened for a moment and closed again, and the zero-sequence voltage says
    /// whether the fault is behind it. The customers behind it count a momentary interruption.
    /// </summary>
    public CommandResult TryEarthSwitch(int id, int sw, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, L("Sa opremom se aparat isključuje i uključuje iz šeme, a rezultat se upisuje ovde"));
        var i = _earth.FindIndex(e => e.Id == id && e.Open);
        if (i < 0) return new CommandResult(false, L("Nema tog zemljospoja"));
        if (sw < 0 || sw >= Model.Switches.Count || !_closed[sw]) return new CommandResult(false, L("Aparat nije uključen"));
        if (!Model.Switches[sw].Remote) return new CommandResult(false, L("Aparat nema daljinsko upravljanje: probu radi ekipa, a rezultat se upisuje ovde"));
        if (_tags[sw] is { } tag) return new CommandResult(false, L($"Zabrana manipulacije: {tag}"));
        var fault = _earth[i];
        var closed = (bool[])_closed.Clone();
        closed[sw] = false;
        var after = Topology.Trace(Model, closed, _sources);
        var gone = fault.Branch is { } b && !after.IsLive(Model.BranchNode(b));
        foreach (var bus in Model.Buses.Where(x => !x.IsSource && _topology.IsLive(x.Index) && !after.IsLive(x.Index))) _momentary += bus.Customers;
        return Record(i, sw, gone, user);
    });

    /// <summary>The result of a trial done in the field or from the diagram.</summary>
    public CommandResult RecordEarthTrial(int id, int sw, bool gone, string user) => Command(() =>
    {
        var i = _earth.FindIndex(e => e.Id == id && e.Open);
        if (i < 0) return new CommandResult(false, L("Nema tog zemljospoja"));
        if (sw < 0 || sw >= Model.Switches.Count) return new CommandResult(false, L("Nema tog aparata"));
        return Record(i, sw, gone, user);
    });

    private CommandResult Record(int i, int sw, bool gone, string user)
    {
        var fault = _earth[i];
        _earth[i] = fault with { Trials = [.. fault.Trials, new EarthTrial(sw, gone, _now, user)] };
        var id = Model.Switches[sw].Id;
        Log(user, L($"Zemljospoj {Model.Substations[fault.Substation].Name}: probno isključenje {id}, napon nultog redosleda {(gone ? L("nestao — kvar je iza") : L("ostao — kvar nije iza"))}"), Severity.Info);
        return new CommandResult(true, gone ? L($"Napon nultog redosleda je nestao: zemljospoj je iza {id}.") : L($"Napon nultog redosleda je ostao: zemljospoj nije iza {id}."));
    }

    /// <summary>
    /// Closes the search. In a simulation only once the faulty section is cut off, and then the fault is repaired with it.
    /// </summary>
    public CommandResult CloseEarthFault(int id, string note, string user) => Command(() =>
    {
        var i = _earth.FindIndex(e => e.Id == id && e.Open);
        if (i < 0) return new CommandResult(false, L("Nema tog zemljospoja"));
        var fault = _earth[i];
        if (fault.Branch is { } b && _topology.IsLive(Model.BranchNode(b)))
            return new CommandResult(false, L("Napon nultog redosleda je još tu: prvo izoluj deo u kome je zemljospoj"));
        _earth[i] = fault with { ClosedAt = _now, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() };
        Log(user, L($"Zemljospoj u mreži {Model.Substations[fault.Substation].Name} završen{(fault.Branch is { } at ? L($" (deonica {Model.Branches[at].Id})") : "")}")
            + (string.IsNullOrWhiteSpace(note) ? "" : $": {note.Trim()}"), Severity.Info);
        return new CommandResult(true, L("Zemljospoj je završen."));
    });

    private void EarthAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var e in _earth.Where(e => e.Open && (e.Branch is not { } b || _topology.IsLive(Model.BranchNode(b)))))
            current[$"earth:{e.Id}"] = (Severity.Critical, L($"Zemljospoj u mreži {Model.Substations[e.Substation].Name} od {e.Since:HH:mm}: traži se probnim isključenjima"));
    }

    private EngineState WithEarthFaults(EngineState state) => state with { EarthFaults = SavedEarthFaults() };

    private List<EarthFaultCase>? SavedEarthFaults() => _earth.Count == 0 ? null : [.. _earth.Where(e => e.Open || e.ClosedAt > _now.AddDays(-7))];

    private void LoadEarthFaults(EngineState state)
    {
        _earth.Clear();
        foreach (var e in state.EarthFaults ?? [])
            if (e.Substation < Model.Substations.Count && (e.Branch is not { } b || b < Model.Branches.Count)
                && e.Trials.All(t => t.Switch < Model.Switches.Count) && e.Indicators.All(x => x.Switch < Model.Switches.Count))
                _earth.Add(e);
    }
}
