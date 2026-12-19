namespace SmartGrid.Core;

/// <summary>
/// The 110 and 35 kV network above the substations. It decides which substations have supply and at what voltage,
/// and its loads are what the substations draw. With equipment its positions come from the list of signals; what is
/// not in the list is kept up to date by people, like the manual apparatus of the medium-voltage network.
/// </summary>
public sealed partial class GridEngine
{
    /// <summary>Change of a supply voltage after which the substation is solved again at once.</summary>
    private const double SupplyChangePu = 0.0005;
    public static string SupplyTripWarning => L("Prekidač je isključila njegova zaštita. Pre uključenja proveri da je kvar otklonjen.");

    private readonly bool[] _supplyClosed = [];
    private readonly string?[] _supplyTags = [];
    private readonly int[] _supplyTaps = [];
    private readonly SupplySolver? _supplySolver;
    private SupplyFlowResult? _supplyFlow;
    /// <summary>Per substation, null when every substation has supply.</summary>
    private bool[]? _available;
    /// <summary>Substations that have supply, null when all have. This is what the tracing starts from.</summary>
    private int[]? _sources;
    private double[]? _supplyPu;
    /// <summary>By the positions, some substation has no supply.</summary>
    private bool _supplyCut;
    /// <summary>See <see cref="SupplyView.Doubtful"/>.</summary>
    private HashSet<int> _doubtful = [];
    /// <summary>The switch that was opened last, in case its effect shows only when the voltage is gone.</summary>
    private string? _supplyCause;

    private Topology Trace(bool[] closed) => Topology.Trace(Model, closed, _sources);

    /// <summary>
    /// Works out which substations have supply. The positions say that. With equipment, a busbar whose voltage is
    /// measured and that nothing else supplies is never taken for dead, because then a position has to be wrong.
    /// </summary>
    private void UpdateAvailability()
    {
        if (Model.Supply is not { } net) { (_available, _sources) = (null, null); return; }
        var available = SupplyTopology.Trace(net, _supplyClosed).Available(Model);
        var doubtful = new HashSet<int>();
        _supplyCut = available.Contains(false);
        if (_supplyCut && _field is { } field)
            foreach (var s in Model.Substations.Where(s => !available[s.Index]))
            {
                // While the measurement is missing, what it has shown last still stands.
                if (field.BusKv[s.Bus] is { } kv ? kv < ShadowCheck.LiveVoltage * Model.Kv(s.Bus) : !_doubtful.Contains(s.Index)) continue;
                if (Topology.Trace(Model, _closed, Supplied(available)).IsLive(s.Bus)) continue;
                available[s.Index] = true;
                doubtful.Add(s.Index);
            }
        _doubtful = doubtful;
        (_available, _sources) = available.Contains(false) ? (available, Supplied(available)) : (null, null);

        static int[] Supplied(bool[] available) => [.. Enumerable.Range(0, available.Length).Where(s => available[s])];
    }

    /// <summary>Solves the supply network for what the substations draw now. Returns true when a supply voltage has moved enough to matter.</summary>
    private bool SolveSupply()
    {
        if (_supplySolver is null) return false;
        var (kw, kvar) = SupplyFlow.Demand(Model, _flow);
        _supplyFlow = _supplySolver.Solve(_supplyClosed, _supplyTaps, kw, kvar);
        _supplyFlow.Taps.CopyTo(_supplyTaps, 0);
        if (!_supplyFlow.Converged) return false;
        var previous = _supplyPu;
        _supplyPu = [.. _supplyFlow.SupplyPu.Select(v => v > 0 ? v : 1)];
        var moved = false;
        for (var s = 0; s < _supplyPu.Length; s++)
        {
            if (Math.Abs(_supplyPu[s] - (previous?[s] ?? 1)) < SupplyChangePu) continue;
            _unsolved?.Add(s);
            moved = true;
        }
        return moved;
    }

    // ---- positions -----------------------------------------------------------------------------

    private bool IsClosed(int sw) => Model.IsSupplySwitch(sw) ? _supplyClosed[sw - Model.Switches.Count] : _closed[sw];

    /// <summary>Applies one switch position in either network.</summary>
    private void SetPosition(int sw, bool close)
    {
        if (Model.IsSupplySwitch(sw)) SetSupplySwitch(sw - Model.Switches.Count, close);
        else SetSwitch(sw, close);
    }

    private void SetSupplySwitch(int index, bool close)
    {
        _supplyClosed[index] = close;
        if (close) _field?.SupplyTrips.Remove(index);
        else _supplyCause = Model.Supply!.Switches[index].Id;
        LookSoon();
        FollowSupply(Model.Supply!.Switches[index].Id);
    }

    /// <summary>Brings the medium-voltage network in line with what has supply now.</summary>
    private void FollowSupply(string? cause)
    {
        var (before, had) = (_topology, _available);
        UpdateAvailability();
        _unsolved = null;
        var changed = Model.Substations.Where(s => (had?[s.Index] != false) != (_available?[s.Index] != false)).Select(s => s.Index).ToHashSet();
        if (changed.Count == 0) return;
        _topology = Trace(_closed);
        var nodes = Enumerable.Range(0, Model.NodeCount)
            .Where(n => changed.Contains(before.NodeSubstation[n]) || changed.Contains(_topology.NodeSubstation[n])).ToList();
        Touch(nodes);
        if (IsLive) DropPlans(nodes, L("promenilo se napajanje iz mreže 110 i 35 kV"));
        Interruptions(-1, before, cause);
        if (cause is not null && _field?.SupplyTrips.Any(i => Model.Supply!.Switches[i].Id == cause) == true) NoteTrip(cause);
    }

    /// <summary>Voltage on a busbar falls a moment after the breaker has opened, and may come back without any switching here.</summary>
    private void FollowVoltages()
    {
        if (!_supplyCut) return;
        FollowSupply(_supplyCause);
        _unsolved = null;
    }

    // ---- commands ------------------------------------------------------------------------------

    /// <param name="sw">Index in the supply network.</param>
    public SwitchPreview PreviewSupply(int sw, bool close)
    {
        lock (_gate)
        {
            if (SupplyObstacle(sw, close) is { } reason) return new SwitchPreview(false, reason, 0, 0);
            var after = SupplyAfter(sw, close);
            var sources = Enumerable.Range(0, after.Length).Where(s => after[s]).ToList();
            var topology = Topology.Trace(Model, _closed, sources);
            var lost = Model.Buses.Where(b => _topology.IsLive(b.Index) && !topology.IsLive(b.Index)).Sum(b => b.Customers);
            var gained = Model.Buses.Where(b => !_topology.IsLive(b.Index) && topology.IsLive(b.Index)).Sum(b => b.Customers);
            return new SwitchPreview(true, null, lost, gained, SupplyWarning(sw, close));
        }
    }

    /// <summary>
    /// Operates a switch of the supply network. In the simulation it moves at once, whether remote or not. With
    /// equipment a command is sent, or the staff of the substation is told to operate it.
    /// </summary>
    /// <param name="sw">Index in the supply network.</param>
    public CommandResult OperateSupply(int sw, bool close, string user) => Command(() =>
    {
        var id = Model.Supply?.Switches[sw].Id;
        if (SupplyObstacle(sw, close) is { } reason)
        {
            Log(user, L($"Odbijena komanda za {id}: {reason}"), Severity.Warning);
            return new CommandResult(false, reason);
        }
        if (SupplyWarning(sw, close) is { } warning) Log(user, L($"Komanda za {id} je zadata uz upozorenje. {warning}"), Severity.Warning);
        if (IsLive)
        {
            var number = Model.SupplySwitchNumber(sw);
            var remote = Commandable(number);
            if (remote) Issue(number, close, user);
            else SendCrew(number, close, user);
            return new CommandResult(true, remote ? L($"Komanda za {id} je poslata, čeka se potvrda položaja") : L($"Manipulacija za {id} je zadata posadi"));
        }
        Log(user, L($"{id} {(close ? L("uključen") : L("isključen"))}{(Model.Supply!.Switches[sw].Remote ? L(" daljinski") : "")}"), Severity.Info);
        SetSupplySwitch(sw, close);
        return new CommandResult(true, L($"{id} je {(close ? L("uključen") : L("isključen"))}"));
    });

    private CommandResult TagSupply(int index, string? tag, string user)
    {
        var id = Model.Supply!.Switches[index].Id;
        _supplyTags[index] = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        Log(user, _supplyTags[index] is null ? L($"Uklonjena zabrana manipulacije na {id}") : L($"Zabrana manipulacije na {id}: {_supplyTags[index]}"), Severity.Info);
        return new CommandResult(true, _supplyTags[index] is null ? L("Zabrana je uklonjena") : L("Zabrana je postavljena"));
    }

    private bool[] SupplyAfter(int sw, bool close)
    {
        var after = (bool[])_supplyClosed.Clone();
        after[sw] = close;
        return SupplyTopology.Trace(Model.Supply!, after).Available(Model);
    }

    /// <summary>The operation would give supply to a substation or take it away.</summary>
    private bool ChangesSupply(int sw, bool close) =>
        !SupplyAfter(sw, close).AsSpan().SequenceEqual(SupplyTopology.Trace(Model.Supply!, _supplyClosed).Available(Model));

    /// <param name="remote">Whether the equipment is to be commanded. Otherwise as the switch is operated now.</param>
    private string? SupplyObstacle(int sw, bool close, bool? remote = null)
    {
        if (Model.Supply is not { } net) return L("Mreža nema napojnu mrežu 110 i 35 kV");
        var (s, number) = (net.Switches[sw], Model.SupplySwitchNumber(sw));
        if (!s.IsOperable) return L($"Na mestu {s.Id} nema rasklopnog aparata");
        if (_supplyTags[sw] is { } tag) return L($"Na {s.Id} je postavljena zabrana manipulacije: {tag}");
        if (_supplyClosed[sw] == close) return L($"{s.Id} je već {(close ? L("uključen") : L("isključen"))}");
        if (_plans.Any(p => p.Status == PlanStatus.Executing) && ChangesSupply(sw, close)) return L("Plan manipulacija se izvršava");
        if (Obstacle(number, remote ?? Commandable(number)) is { } obstacle) return obstacle;
        if (_jobs.Any(j => j.Switch == number)) return L("Posadi je već zadata manipulacija ovim aparatom");
        // A substation that gets supply back while a coupler feeds its busbar from another one would run in parallel with it.
        var after = SupplyAfter(sw, close);
        foreach (var x in Model.Substations)
        {
            if (!after[x.Index] || _available?[x.Index] != false || !_topology.IsLive(x.Bus)) continue;
            var other = Model.Substations[_topology.NodeSubstation[x.Bus]].Name;
            return L($"Uključenje {s.Id} bi paralelno povezalo {x.Name} i {other} preko spojnog polja. Prvo ga isključi.");
        }
        return null;
    }

    private string? SupplyWarning(int sw, bool close)
    {
        if (!close || _field is not { SupplyTrips.Count: > 0 } field) return null;
        var element = Model.Supply!.Switches[sw].Element;
        // The other end of a line that has tripped leads to the same fault.
        return field.SupplyTrips.Any(i => Model.Supply.Switches[i].Element == element) ? SupplyTripWarning : null;
    }

    // ---- what is shown ---------------------------------------------------------------------------

    private SupplyView? BuildSupplyView() => _supplyFlow is null ? null
        : SupplyView.Create(Model, _supplyClosed, _supplyFlow, _available, _field?.CurrentA, _field?.FeederKw, _field?.BusKv) with
        {
            Tags = [.. _supplyTags], Trips = _field is { SupplyTrips.Count: > 0 } field ? [.. field.SupplyTrips] : [], Doubtful = [.. _doubtful],
        };

    private void SupplyAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (Model.Supply is not { } net || BuildSupplyView() is not { } view) return;
        foreach (var i in view.Trips)
            current[$"supplytrip:{net.Switches[i].Id}"] = (Severity.Critical, L($"Prekidač {net.Switches[i].Id} je isključila zaštita"));
        foreach (var s in Model.Substations.Where(s => _available?[s.Index] == false))
            current[$"nosupply:{s.Index}"] = (Severity.Warning, _topology.IsLive(s.Bus)
                ? L($"{s.Name} nema napajanje iz mreže 110 i 35 kV. Sabirnica se napaja preko spojnog polja.")
                : L($"{s.Name} nema napajanje iz mreže 110 i 35 kV"));
        if (!view.Flow.Converged)
            current["supply"] = (Severity.Critical, L("Proračun mreže 110 i 35 kV nema rešenje. Napon napojnih TS je procenjen kao nazivni."));
        foreach (var e in net.Elements.Where(e => view.Flow.Converged || view.CurrentMeasured[e.Index]))
        {
            var what = e.Kind switch
            {
                SupplyKind.Transformer => L($"transformatora {e.Id}"),
                SupplyKind.Coupler => L($"spojnog polja {e.Id}"),
                SupplyKind.Line => L($"voda {e.Id}"),
                _ => null,
            };
            if (what is not null && view.LoadingPercent[e.Index] >= 77) LimitAlarm(current, $"supply:{e.Id}", view.LoadingPercent[e.Index], 80, 100, 3, L($"Opterećenje {what}"));
        }
        foreach (var b in net.Buses.Where(b => view.Flow.Converged || view.VoltageMeasured[b.Index]))
            if (view.VoltageKv[b.Index] / b.Kv is var pu && Math.Abs(pu - 1) * 100 is >= 9.7 and var deviation)
                LimitAlarm(current, $"supplyvolt:{b.Id}", deviation, 10, 15, 0.3, L($"{(pu < 1 ? L("Nizak") : L("Visok"))} napon {b.Kv:0} kV {b.Id}: odstupanje"));
    }
}
