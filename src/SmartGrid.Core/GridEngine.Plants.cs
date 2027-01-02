namespace SmartGrid.Core;

// Solar plants. In the simulation a limitation takes effect at once. With equipment nothing is sent to a plant: the
// system says what is needed, people agree it with the operator of the plant and record it here.
public sealed partial class GridEngine
{
    private const string Plants = "Elektrane";
    /// <summary>A measurement above the agreed power by more than this share of the approved power is worth an alarm.</summary>
    private const double ExcessShare = 0.05;
    /// <summary>A disconnected plant must give nothing. Less than this is the error of the measurement.</summary>
    private const double OffKw = 5;

    private readonly double[] _plantKw, _plantPossible;
    private readonly Curtailment?[] _curtailed;
    private readonly PlantRequest?[] _plantRequests;
    /// <summary>When the inverters of a station deliver again after its last interruption.</summary>
    private readonly DateTime[] _pvReturns;
    private readonly Dictionary<Guid, Curtailment> _unsavedCurtailments = [];
    private int _curtailmentVersion;

    /// <param name="solar">Fraction of the installed power that the weather allows now.</param>
    private void UpdateProduction(double solar)
    {
        foreach (var b in Model.Buses) _pv[b.Index] = Delivers(b.Index) ? b.PvKwp * solar : 0;
        foreach (var p in Model.Plants)
        {
            _plantPossible[p.Index] = Delivers(p.Bus) ? p.PossibleKw(solar) : 0;
            _plantKw[p.Index] = (_topology.IsLive(p.Bus) ? _field?.PlantKw[p.Index] : 0) ?? Math.Min(_plantPossible[p.Index], p.Kw * Allowed(p.Index) / 100);
            _pv[p.Bus] += _plantKw[p.Index];
        }
    }

    /// <summary>Inverters need the voltage of the network, so without it they do not feed even their own station.</summary>
    private bool Delivers(int bus) => _topology.IsLive(bus) && _now >= _pvReturns[bus];

    private double Allowed(int plant) => _curtailed[plant] is { } c ? c.Percent : 100;

    private void ProductionStopped(int bus)
    {
        _pv[bus] = 0;
        foreach (var p in Model.PlantsAt(bus)) _plantKw[p.Index] = _plantPossible[p.Index] = 0;
    }

    private ProductionInput Production(DateTime from, TimeSpan horizon) => new(from, horizon, [.. Model.Plants.Select(p => Allowed(p.Index))], Outlook(), _sky);

    /// <summary>The forecast of the weather, for the clouds over the solar plants. Empty when none is known.</summary>
    private IReadOnlyList<WeatherWindow> _sky = [];

    /// <summary>The forecast clouds count from now on; without them the checks of plants take a clear sky.</summary>
    public void SetSky(IReadOnlyList<WeatherWindow> forecast)
    {
        lock (_gate) _sky = [.. forecast.Where(w => w.CloudPercent is not null).OrderBy(w => w.From)];
    }

    /// <summary>The forecast says how cloudy the sky is in the next day.</summary>
    public bool SkyForecast
    {
        get { lock (_gate) return Production(_now, TimeSpan.FromHours(24)).Cloudy; }
    }

    /// <summary>Energy that the limitations have cost in the last <paramref name="hours"/>.</summary>
    private void CountCurtailed(double hours)
    {
        foreach (var p in Model.Plants)
            if (_curtailed[p.Index] is { } c && _plantPossible[p.Index] > _plantKw[p.Index])
                _curtailed[p.Index] = c with { EnergyKwh = c.EnergyKwh + (_plantPossible[p.Index] - _plantKw[p.Index]) * hours };
    }

    // ---- limitations -----------------------------------------------------------------------------

    /// <summary>Limits or disconnects a plant, or lets it work without a limit. With equipment this records what was agreed with its operator.</summary>
    /// <param name="percent">Of the approved power; 100 ends the limitation.</param>
    public CommandResult LimitPlant(int plant, double percent, bool disconnect, string reason, string user) => Command(() =>
    {
        if (plant < 0 || plant >= Model.Plants.Count) return new(false, L("Elektrana ne postoji"));
        var p = Model.Plants[plant];
        if (disconnect) percent = 0;
        if (!double.IsFinite(percent) || percent is < 0 or > 100) return new(false, L("Ograničenje mora da bude od 0 do 100 %"));
        var lift = !disconnect && percent == 100;
        if (!lift && string.IsNullOrWhiteSpace(reason)) return new(false, L("Upiši razlog ograničenja"));
        if (_curtailed[plant] is { Disconnected: true } && !disconnect && WorkAround(p.Bus) is { } order)
            return new(false, L($"{p.Id} je u delu mreže gde se radi po nalogu {order}. Može da se priključi kada se ukinu zabrane tog naloga."));
        if (lift && _curtailed[plant] is null) { _plantRequests[plant] = null; return new(true, L($"{p.Id} radi bez ograničenja")); }
        // What was agreed on a request of congestion management stays under it, so that it is also given back when no longer needed.
        var congestion = !disconnect && !lift && _plantRequests[plant] is { Plan: CongestionPlan } asked && percent <= asked.Percent + 0.5;
        Curtail(plant, percent, disconnect, lift ? "" : reason.Trim(), user, congestion ? CongestionPlan : 0);
        var text = _curtailed[plant] is { } c ? L($"{p.Id} je {c.Text}") : L($"{p.Id} radi bez ograničenja");
        Log(user, text + (lift ? "" : $": {reason.Trim()}") + (IsLive ? " (" + L("dogovoreno sa elektranom") + ")" : ""), Severity.Info);
        return new(true, text);
    });

    private void Curtail(int plant, double percent, bool disconnect, string reason, string user, int plan)
    {
        if (_curtailed[plant] is { } old) Record(old with { EndedAt = _now });
        var p = Model.Plants[plant];
        _curtailed[plant] = !disconnect && percent >= 100 ? null
            : new Curtailment(Guid.NewGuid(), p.Id, p.Name, p.Kw, percent, disconnect, reason, user, _now, Plan: plan);
        if (_curtailed[plant] is { } c) Record(c);
        _plantRequests[plant] = null;
        // At once, so that nobody looks at the old output.
        var before = _plantKw[plant];
        if (_field?.PlantKw[plant] is null) _plantKw[plant] = Math.Min(_plantPossible[plant], p.Kw * Allowed(plant) / 100);
        _pv[p.Bus] += _plantKw[plant] - before;
        Unsolved(p.Bus);
    }

    private void Record(Curtailment c) => _unsavedCurtailments[c.Id] = c with { Version = ++_curtailmentVersion };

    /// <summary>The order in whose name something around the station is banned, when the station is in a switched off part of the network.</summary>
    private int? WorkAround(int bus)
    {
        if (_topology.IsLive(bus)) return null;
        return Topology.Flood(Model, _closed, [bus]).SelectMany(Model.SwitchesAt).Where(sw => _tagOrders[sw] != 0).Select(sw => (int?)_tagOrders[sw]).FirstOrDefault();
    }

    /// <summary>What a plan needs from the plants, before its first switching.</summary>
    private void LimitFor(SwitchingPlan plan)
    {
        if (plan.Production is not { Limits: { Count: > 0 } limits }) return;
        foreach (var limit in limits)
        {
            if (Model.Plants.FirstOrDefault(p => p.Id == limit.Plant) is not { } p || Allowed(p.Index) <= limit.Percent) continue;
            var reason = L($"Plan manipulacija{At(plan)}");
            if (IsLive) _plantRequests[p.Index] = new(limit.Percent, reason, plan.Id);
            else
            {
                Curtail(p.Index, limit.Percent, false, reason, Flisr, plan.Id);
                Log(Flisr, L($"{p.Id} je {_curtailed[p.Index]!.Text} zbog plana{At(plan)}"), Severity.Info);
            }
        }
    }

    /// <summary>Plants that were limited for a plan may work as before once their feeder is in its normal state again.</summary>
    private void ReleasePlants()
    {
        if (Model.Plants.Count == 0) return;
        var moved = Deviations().SelectMany(d => d.Feeders).ToHashSet();
        foreach (var p in Model.Plants)
        {
            if (_holder[p.Bus] != 0 || FeedersOf(p.Bus).Any(moved.Contains)) continue;
            if (_plantRequests[p.Index] is { Percent: < 100 }) _plantRequests[p.Index] = null;
            if (_curtailed[p.Index] is not { } c || c.Disconnected || c.Plan <= 0) continue;
            if (IsLive) _plantRequests[p.Index] = new(100, L("Mreža je vraćena u osnovno stanje"), c.Plan);
            else
            {
                Curtail(p.Index, 100, false, "", Flisr, 0);
                Log(Flisr, L($"{p.Id} radi bez ograničenja, mreža je vraćena u osnovno stanje"), Severity.Info);
            }
        }
    }

    private void PlantAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var p in Model.Plants)
        {
            if (_plantRequests[p.Index] is { } r)
                current[$"plant:{p.Id}"] = (r.Percent < 100 ? Severity.Warning : Severity.Info, r.Percent < 100
                    ? L($"Dogovori sa {p.Id} ograničenje na {r.Percent:0} %: {r.Reason}") : L($"{p.Id} može ponovo bez ograničenja: {r.Reason}"));
            if (DeliversWhileOff(p) is { } off)
                current[$"excess:{p.Id}"] = (Severity.Critical, L($"{p.Id} je upisana kao isključena, a merenje pokazuje {off:0} kW"));
            else if (_curtailed[p.Index] is { Disconnected: false } c && _field?.PlantKw[p.Index] is { } kw && kw > p.Kw * (c.Percent / 100 + ExcessShare))
                current[$"excess:{p.Id}"] = (Severity.Warning, L($"{p.Id} daje više snage nego što je dogovoreno, a {c.Text} je"));
        }
    }

    private double? DeliversWhileOff(PowerPlant p) =>
        _curtailed[p.Index] is { Disconnected: true } && _field?.PlantKw[p.Index] is > OffKw and var kw ? kw : null;

    /// <summary>Why people may not begin to work there, as far as the plants are concerned.</summary>
    private string? PlantObstacle(GridElement element)
    {
        foreach (var p in element.Nodes(Model).Where(n => !Model.IsBranchNode(n)).SelectMany(Model.PlantsAt))
        {
            if (_curtailed[p.Index] is not { Disconnected: true }) return L($"Elektrana {p.Id} nije isključena. Isključi je na stranici Elektrane pre početka rada.");
            if (DeliversWhileOff(p) is { } kw) return L($"Elektrana {p.Id} je upisana kao isključena, a merenje pokazuje {kw:0} kW. Proveri sa elektranom pre početka rada.");
        }
        return null;
    }

    // ---- persistence -----------------------------------------------------------------------------

    private EngineState WithPlants(EngineState state) => state with
    {
        Curtailments = [.. _curtailed.OfType<Curtailment>()],
        PlantRequests = Model.Plants.Where(p => _plantRequests[p.Index] is not null).ToDictionary(p => p.Id, p => _plantRequests[p.Index]!),
        PvReturns = Model.Buses.Where(b => _pvReturns[b.Index] > _now).ToDictionary(b => b.Id, b => _pvReturns[b.Index]),
        Congestion = _congestion == CongestionMode.Off ? null : _congestion,
    };

    private List<Curtailment> UnsavedCurtailments() =>
        [.. _unsavedCurtailments.Values.Select(c => _curtailed.FirstOrDefault(o => o?.Id == c.Id) is { } open ? c with { EnergyKwh = open.EnergyKwh } : c)];

    private void LoadPlants(EngineState state)
    {
        var plants = Model.Plants.ToDictionary(p => p.Id, p => p.Index);
        foreach (var c in state.Curtailments ?? [])
            if (plants.TryGetValue(c.Plant, out var i)) _curtailed[i] = c; else Record(c with { EndedAt = _now });
        foreach (var (id, request) in state.PlantRequests ?? [])
            if (plants.TryGetValue(id, out var i)) _plantRequests[i] = request;
        _congestion = state.Congestion ?? CongestionMode.Off;
        if (state.PvReturns is not { Count: > 0 } returns) return;
        foreach (var b in Model.Buses) if (returns.TryGetValue(b.Id, out var at)) _pvReturns[b.Index] = at;
    }

    private void ShiftPlants(TimeSpan by)
    {
        for (var b = 0; b < _pvReturns.Length; b++) if (_pvReturns[b] > DateTime.MinValue) _pvReturns[b] += by;
        for (var p = 0; p < _curtailed.Length; p++)
            if (_curtailed[p] is { } c) Record(_curtailed[p] = c with { StartedAt = c.StartedAt + by });
    }

    private PlantStatus[] PlantStates() => [.. Model.Plants.Select(p => new PlantStatus(_plantKw[p.Index], _plantPossible[p.Index], _field?.PlantKw[p.Index],
        _curtailed[p.Index], _plantRequests[p.Index], _topology.IsLive(p.Bus) && _pvReturns[p.Bus] > _now ? _pvReturns[p.Bus] : null))];

    /// <summary>What the sun may do to the network after the plan.</summary>
    private static SwitchingPlan WithProduction(GridModel model, SwitchingPlan plan, bool[] closed, PlanConditions conditions, ProductionInput input)
    {
        if (plan.Steps.Count == 0 || plan.Kind == PlanKind.ReturnToNormal) return plan;
        var work = (bool[])closed.Clone();
        foreach (var step in plan.Steps) work[step.Switch] = step.Close;
        var (before, after) = (Topology.Trace(model, closed, plan.Substations), Topology.Trace(model, work, plan.Substations));
        // A part that only lost its supply has nobody to produce.
        int[] ends = [.. plan.Steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) }).Where(after.IsLive).Distinct()];
        return ends.Length == 0 ? plan : plan with { Production = PlantStudy.Check(model, before, after, plan.Substations, ends, conditions, input) };
    }

    // ---- studies ---------------------------------------------------------------------------------

    private (bool[] Closed, int[]? Sources, PlanConditions Conditions, ProductionInput Input) PresentForStudy(TimeSpan horizon)
    {
        lock (_gate) return ((bool[])_closed.Clone(), _sources, Conditions(), Production(_now, horizon));
    }

    /// <summary>What the sun may bring in the next hours in the present state, for every substation with solar plants.</summary>
    /// <returns>Only substations where something produces.</returns>
    public IReadOnlyList<(int Substation, ProductionCheck Check)> StudyPlants()
    {
        var (closed, sources, conditions, input) = PresentForStudy(RestorationHorizon);
        var topology = Topology.Trace(Model, closed, sources);
        var concerned = Model.Buses.Where(b => b.PvKwp > 0).Select(b => b.Index).Concat(Model.Plants.Select(p => p.Bus))
            .Select(b => topology.NodeSubstation[b]).Where(s => s >= 0).Distinct().Order();
        return [.. concerned.Select(s => (s, topology.Loops.Contains(s) ? null : PlantStudy.Check(Model, null, topology, [s], Nodes(s), conditions, input, demand: 1)))
            .Where(x => x.Item2 is not null).Select(x => (x.s, x.Item2!))];

        int[] Nodes(int s) => [.. Model.Feeders.Select(f => Model.BranchNode(Model.Switches[f.HeadSwitch].Branch)).Where(n => topology.NodeSubstation[n] == s)];
    }

    public IReadOnlyList<ProductionPoint> ForecastPlants(int substation)
    {
        var (closed, sources, conditions, input) = PresentForStudy(TimeSpan.FromHours(24));
        return PlantStudy.Forecast(Model, Topology.Trace(Model, closed, sources), substation, conditions, input);
    }

    /// <summary>A new consumer or charger at a station, see <see cref="LoadStudy"/>.</summary>
    public LoadCheck? CheckLoad(int bus, double kw, IReadOnlyDictionary<int, double>? promised = null)
    {
        var (_, _, conditions, _) = PresentForStudy(RestorationHorizon);
        return LoadStudy.Check(Model, bus, kw, conditions with { SupplyClosed = Model.Supply?.NormalState() }, promised);
    }

    public ConnectionCheck? CheckConnection(int bus, double kw, double maxVoltage, double maxChange, IReadOnlyDictionary<int, double>? promised = null)
    {
        var (_, _, conditions, _) = PresentForStudy(RestorationHorizon);
        return PlantStudy.CheckConnection(Model, bus, kw, maxVoltage, maxChange, conditions with { SupplyClosed = Model.Supply?.NormalState() }, promised);
    }
}
