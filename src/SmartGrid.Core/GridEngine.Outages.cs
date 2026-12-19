namespace SmartGrid.Core;

// Outage records follow from the topology alone. Nobody opens or closes them by hand, so none can be forgotten.
public sealed partial class GridEngine
{
    private readonly List<Outage> _outages = [];
    private readonly Dictionary<Guid, Outage> _unsavedOutages = [];
    private readonly Dictionary<Guid, double> _outageEnergy = [];
    /// <summary>The outage in which a station is without supply now.</summary>
    private readonly Guid[] _outageOf;
    /// <summary>The work order that owns the ban on a switch, 0 when a dispatcher set it.</summary>
    private readonly int[] _tagOrders;

    /// <summary>What records made outside the engine belong to. See <see cref="EngineState.Scope"/>.</summary>
    public string Scope => EngineState.ScopeOf(IsLive, _field?.Setup.Trial ?? false, Model.Name);

    /// <summary>Brings the records in line with the topology after switch <paramref name="sw"/> has moved.</summary>
    /// <param name="sw">-1 when the reason is not known.</param>
    private void TrackOutages(int sw, Topology? before, string? cause = null)
    {
        if (_warmingUp) return;
        var restored = new Dictionary<Guid, HashSet<string>>();
        var lost = new List<Bus>();
        foreach (var b in Model.Buses)
        {
            var live = Supplied(b.Index);
            if (!live && _outageOf[b.Index] == Guid.Empty) lost.Add(b);
            if (!live || _outageOf[b.Index] == Guid.Empty) continue;
            if (!restored.TryGetValue(_outageOf[b.Index], out var stations)) restored[_outageOf[b.Index]] = stations = [];
            stations.Add(b.Id);
            _outageOf[b.Index] = Guid.Empty;
        }
        foreach (var (id, stations) in restored)
            Change(id, o => o with { Stations = [.. o.Stations.Select(s => s.To is null && stations.Contains(s.Station) ? s with { To = _now } : s)] });

        if (lost.Count == 0) return;
        var added = lost.Select(b => new Interruption(b.Id, b.Name, b.Customers, _outSince[b.Index] ?? _now)).ToList();
        Guid outage;
        if (RestoredOutage(sw) is { } running)
        {
            outage = running.Id;
            Change(outage, o => o with { Stations = [.. o.Stations, .. added] });
        }
        else
        {
            var fault = sw < 0 ? _faults.LastOrDefault() : _faults.LastOrDefault(f => f.TrippedBreaker == sw);
            var device = fault?.TrippedBreaker ?? sw;
            // An outage of several feeders, such as the loss of a whole substation, belongs to none of them.
            var feeders = before is null ? [] : lost.Select(b => before.NodeFeeder[b.Index]).Where(f => f >= 0).Distinct().ToList();
            var feeder = feeders.Count == 1 ? feeders[0] : -1;
            if (feeder < 0 && device >= 0) feeder = Model.FeederOfHead(device);
            var started = new Outage(Guid.NewGuid(), fault is null ? OutageOrigin.Switching : OutageOrigin.Trip,
                device < 0 ? cause ?? "" : Model.Switches[device].Id, feeder < 0 ? "" : Model.Feeders[feeder].Id, added.Min(s => s.From), null, added, fault?.Id ?? 0);
            outage = started.Id;
            _outages.Add(started);
            _unsavedOutages[outage] = started;
            _outageEnergy[outage] = 0;
        }
        foreach (var b in lost) _outageOf[b.Index] = outage;
    }

    /// <summary>Customers interrupted while supply is being restored after a fault belong to the same outage.</summary>
    private Outage? RestoredOutage(int sw) =>
        _plans.Find(p => p is { Status: PlanStatus.Executing, Kind: not PlanKind.ReturnToNormal } && p.Steps.Any(s => s.Switch == sw && !s.Close)) is { } plan
            ? _outages.LastOrDefault(o => o.EndedAt is null && _faults.Any(f => f.Id == o.FaultId && f.Nodes.Overlaps(AreaOf(plan)))) : null;

    private void Change(Guid id, Func<Outage, Outage> change)
    {
        var i = _outages.FindIndex(o => o.Id == id);
        if (i < 0) return;
        var next = change(_outages[i]);
        next = next with
        {
            Version = _outages[i].Version + 1,
            EndedAt = next.Stations.Any(s => s.To is null) ? null : next.EndedAt ?? next.Stations.Max(s => s.To),
            EnergyKwh = _outageEnergy.GetValueOrDefault(id),
        };
        _outages[i] = next;
        _unsavedOutages[id] = next;
        _revision++;
        // A finished outage is still needed while its fault can be located or repaired.
        if (next.EndedAt is null || _faults.Any(f => f.Id == next.FaultId)) return;
        _outages.RemoveAt(i);
        _outageEnergy.Remove(id);
    }

    /// <summary>The opening of this breaker was the work of the protection.</summary>
    private void NoteTrip(int breaker, int faultId = 0) => NoteTrip(Model.SwitchId(breaker), faultId);

    private void NoteTrip(string name, int faultId = 0)
    {
        if (_outages.LastOrDefault(o => o.EndedAt is null && o.Device == name) is { } outage)
            Change(outage.Id, o => o with { Origin = OutageOrigin.Trip, FaultId = faultId });
    }

    private void NoteFaultPlace(Fault fault)
    {
        foreach (var outage in _outages.Where(o => o.FaultId == fault.Id).ToList())
            Change(outage.Id, o => o with { Section = Model.Branches[fault.Branch].Id });
    }

    /// <summary>Call after the fault has been removed from the list.</summary>
    private void NoteRepair(Fault fault)
    {
        foreach (var outage in _outages.Where(o => o.FaultId == fault.Id).ToList())
            Change(outage.Id, o => o with { RepairedAt = _now });
    }

    private void LoadOutages(IEnumerable<Outage> outages)
    {
        _outages.AddRange(outages);
        var buses = Model.Buses.ToDictionary(b => b.Id, b => b.Index);
        foreach (var o in _outages)
        {
            _outageEnergy[o.Id] = o.EnergyKwh;
            foreach (var s in o.Stations.Where(s => s.To is null))
                if (buses.TryGetValue(s.Station, out var bus)) _outageOf[bus] = o.Id;
        }
    }

    /// <summary>The same network under a new name: whatever was found at the start is replaced by the real records.</summary>
    private void ReplaceOutages(IEnumerable<Outage> outages)
    {
        _outages.Clear();
        _outageEnergy.Clear();
        _unsavedOutages.Clear();
        Array.Clear(_outageOf);
        TakeOverOutages(outages);
        TrackOutages(-1, null);
        Snapshot = BuildSnapshot();
    }

    /// <summary>Takes over running outages. Stations that the new model does not know leave them now.</summary>
    private void TakeOverOutages(IEnumerable<Outage> outages)
    {
        LoadOutages(outages);
        var known = Model.Buses.Select(b => b.Id).ToHashSet();
        // Every record is saved again, because it may now belong to another scope.
        foreach (var o in _outages.ToList())
            Change(o.Id, x => x with { Stations = [.. x.Stations.Select(s => s.To is null && !known.Contains(s.Station) ? s with { To = _now } : s)] });
    }

    private void ShiftOutages(TimeSpan by)
    {
        foreach (var o in _outages.Where(o => o.EndedAt is null).ToList())
            Change(o.Id, x => x with { StartedAt = x.StartedAt + by, Stations = [.. x.Stations.Select(s => s with { From = s.From + by, To = s.To + by })] });
    }

    private List<Outage> OutagesWithEnergy() => [.. _outages.Select(o => o with { EnergyKwh = _outageEnergy.GetValueOrDefault(o.Id) })];

    // ---- work orders -------------------------------------------------------------------------

    /// <summary>
    /// Bans all the switches around a place of work in the name of a work order, or none of them. Only the same
    /// order can lift these bans.
    /// </summary>
    public CommandResult Secure(IReadOnlyList<int> switches, int order, string text, string user) => Command(() => Ban(switches, order, text, user));

    private CommandResult Ban(IReadOnlyList<int> switches, int order, string text, string user)
    {
        foreach (var sw in switches)
        {
            if (_tagOrders[sw] == order) continue;
            var id = Model.Switches[sw].Id;
            if (_tags[sw] is { } tag) return new(false, L($"Na {id} već postoji zabrana: {tag}"));
            if (NotSafelyOpen(sw) is { } reason) return new(false, reason);
            if (_jobs.Any(j => j.Switch == sw)) return new(false, L($"Za {id} postoji nalog ekipi za manipulaciju. Prvo ga završi ili otkaži."));
            if (_plans.Any(p => p.Status == PlanStatus.Executing && p.Steps.Any(s => s.Switch == sw && s.Status == StepStatus.Pending)))
                return new(false, L($"{id} je u planu koji se izvršava"));
        }
        foreach (var sw in switches)
        {
            _tags[sw] = text;
            _tagOrders[sw] = order;
            Touch(Ends(sw));
        }
        Log(user, L($"Postavljene zabrane za nalog {order}: {Names(switches)}"), Severity.Warning);
        return new(true, L("Zabrane su postavljene"));
    }

    public CommandResult Release(int order, string user) => Command(() =>
    {
        // Zero means a ban set by a dispatcher, which no order may lift.
        if (order <= 0) return new(false, L("Nalog ne postoji"));
        var switches = Model.Switches.Where(s => _tagOrders[s.Index] == order).Select(s => s.Index).ToList();
        if (switches.Count == 0) return new(true, L("Nalog nema zabrana"));
        var works = _plans.Where(p => IsWorkOpen(p) && p.Work!.Order == order).ToList();
        foreach (var sw in switches)
        {
            (_tags[sw], _tagOrders[sw]) = (null, 0);
            Touch(Ends(sw));
        }
        Log(user, L($"Uklonjene zabrane za nalog {order}: {Names(switches)}"), Severity.Warning);
        if (works.Count == 0) return new(true, L("Zabrane su uklonjene"));
        AskReturn(works);
        return new(true, L("Zabrane su uklonjene. Predlaže se povratak u osnovno stanje."));
    });

    /// <summary>Why work at this place must not begin, or null when it is separated and secured for the order.</summary>
    public string? WorkObstacle(GridElement element, int order)
    {
        lock (_gate)
        {
            var boundary = element.Boundary(Model);
            if (boundary.Count == 0) return L("Mesto rada ne može da se odvoji od mreže");
            foreach (var sw in boundary)
            {
                if (NotSafelyOpen(sw) is { } reason) return reason;
                if (_tagOrders[sw] != order) return L($"Na {Model.Switches[sw].Id} nije postavljena zabrana za ovaj nalog");
            }
            return element.Nodes(Model).Any(_topology.IsLive) ? L("Mesto rada je pod naponom") : PlantObstacle(element);
        }
    }

    private string? NotSafelyOpen(int sw)
    {
        var id = Model.Switches[sw].Id;
        if (_closed[sw]) return L($"{id} je uključen");
        if (_field is not { } field) return null;
        if (field.Positions[sw] == PositionQuality.Unknown) return L($"Položaj {id} nije pouzdan");
        return field.Pending.Any(p => p.Switch == sw) ? L($"Za {id} se čeka potvrda komande") : null;
    }

    private string Names(IEnumerable<int> switches) => string.Join(", ", switches.Select(sw => Model.Switches[sw].Id));
}
