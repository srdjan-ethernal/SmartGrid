namespace SmartGrid.Core;

/// <summary>What a transformer of a substation may carry, from the temperature of its oil.</summary>
/// <param name="Percent">For the hours of a restoration, in percent of the rating.</param>
public sealed record TransformerAllowance(int Substation, double TopOil, double LoadingPercent, double Percent, DateTime At);

/// <summary>A transformer 10/0,4 kV in a station with a temperature sensor.</summary>
/// <param name="RatingEstimated">The rating is not in the register, so it is the smallest usual size that carries the peak of the station.</param>
public sealed record StationTransformer(double TopOil, double RatedKva, bool RatingEstimated);

/// <summary>How warm a transformer of a station gets over the next day.</summary>
public sealed record StationOutlook(int Bus, StationTransformer Transformer, TransformerOutlook Outlook, bool Known);

public sealed partial class GridEngine
{
    private readonly Dictionary<int, TransformerAllowance> _allowances = [];
    private Dictionary<int, TransformerThermal> _thermalData = [];
    private Dictionary<int, StationTransformer> _stationTransformers = [];
    private readonly Dictionary<int, StationOutlook> _stationOutlooks = [];
    /// <summary>Stations named in the summary alarm.</summary>
    private const int NamedInAlarm = 5;

    /// <summary>
    /// The thermal data of the transformers from their factory reports, by the bus of their station or substation. The others
    /// keep the usual values. Takes effect with the next temperatures.
    /// </summary>
    public void SetTransformerData(IReadOnlyDictionary<int, TransformerThermal> byBus)
    {
        lock (_gate)
        {
            _thermalData = byBus.Where(x => x.Key >= 0 && x.Key < Model.Buses.Count).ToDictionary(x => x.Key, x => x.Value);
            _outlookAt = DateTime.MinValue;
        }
    }

    public TransformerThermal ThermalOf(int bus, TransformerThermal usual) => _thermalData.TryGetValue(bus, out var t) ? t : usual;

    /// <summary>How warm each transformer 10/0,4 kV with a sensor gets over the next day, the earliest past its limits first.</summary>
    public IReadOnlyList<StationOutlook> StationOutlooks
    {
        get { lock (_gate) return [.. _stationOutlooks.Values.OrderBy(o => o.Outlook.Over?.At ?? DateTime.MaxValue).ThenByDescending(o => o.Outlook.Hottest.HotSpot)]; }
    }

    /// <summary>The transformers of the stations whose temperature sensors report now, by bus.</summary>
    public void SetStationTransformers(IReadOnlyDictionary<int, StationTransformer> byBus)
    {
        lock (_gate)
        {
            var changed = !_stationTransformers.Keys.ToHashSet().SetEquals(byBus.Keys)
                || byBus.Any(x => !_stationTransformers.TryGetValue(x.Key, out var old) || Math.Abs(old.TopOil - x.Value.TopOil) > OilChange || old.RatedKva != x.Value.RatedKva);
            _stationTransformers = byBus.Where(x => x.Key >= 0 && x.Key < Model.Buses.Count && x.Value.RatedKva > 0).ToDictionary(x => x.Key, x => x.Value);
            if (!changed && _now - _stationOutlookAt < OutlookEvery && _stationOutlookAt <= _now) return;
            _stationOutlookAt = _now;
            StudyStationOutlooks();
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    private DateTime _stationOutlookAt = DateTime.MinValue;

    /// <summary>The loading of a station transformer is the demand of the station: nobody measures it there.</summary>
    private void StudyStationOutlooks()
    {
        _stationOutlooks.Clear();
        if (_stationTransformers.Count == 0) return;
        var outlook = Outlook();
        var hours = (int)TransformerOutlook.Horizon.TotalHours;
        var forecasts = Enumerable.Range(1, hours).Select(h => outlook.Peak(_now.AddHours(h), TimeSpan.Zero).Kw).ToList();
        foreach (var (bus, t) in _stationTransformers)
        {
            var station = Model.Buses[bus];
            double Percent(double kw) => kw / Math.Max(0.5, station.PowerFactor) / t.RatedKva * 100;
            var loadings = new List<double> { Supplied(bus) ? Percent(Math.Max(0, _demand[bus])) : 0 };
            foreach (var kw in forecasts) loadings.Add(Percent(Math.Max(0, kw[bus])));
            var known = _thermalData.TryGetValue(bus, out var data);
            _stationOutlooks[bus] = new(bus, t, TransformerOutlook.Study(bus, t.TopOil, _now, loadings, known ? data : TransformerThermal.Distribution), known);
        }
    }

    /// <summary>One alarm for all station transformers: there may be thousands.</summary>
    private void StationThermalAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        var over = _stationOutlooks.Values.Where(o => o.Outlook.Over is not null).OrderBy(o => o.Outlook.Over!.At).ToList();
        if (over.Count == 0) return;
        var named = string.Join(", ", over.Take(NamedInAlarm).Select(o => $"{Model.Buses[o.Bus].Id} {(o.Outlook.Over!.At <= _now ? L("već sada") : L($"oko {o.Outlook.Over.At:HH:mm}"))}"));
        current["thermal-stations"] = (over.Any(o => o.Outlook.Emergency) ? Severity.Critical : Severity.Warning,
            L($"Transformatori u trafostanicama: {over.Count} po prognozi prelazi dozvoljenu temperaturu ({named}{(over.Count > NamedInAlarm ? ", …" : "")}). Spisak je na strani Senzori u stanicama."));
    }
    private readonly Dictionary<int, TransformerOutlook> _outlooks = [];
    private DateTime _outlookAt = DateTime.MinValue;
    /// <summary>The forecast changes slowly; the outlook is worked out again after this long.</summary>
    public static TimeSpan OutlookEvery { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>A change of the oil larger than this is worked out at once.</summary>
    private const double OilChange = 2;

    /// <summary>How warm each transformer with a temperature sensor gets over the next day.</summary>
    public IReadOnlyList<TransformerOutlook> Outlooks { get { lock (_gate) return [.. _outlooks.Values.OrderBy(o => o.Substation)]; } }

    public IReadOnlyList<TransformerAllowance> Allowances { get { lock (_gate) return [.. _allowances.Values.OrderBy(a => a.Substation)]; } }

    /// <summary>
    /// The oil temperatures that the sensors on the transformers of the substations report now. A transformer without a
    /// fresh reading is judged by its rating again. Plans made from here on reckon with what each may carry.
    /// </summary>
    public void SetTransformerTemperatures(IReadOnlyDictionary<int, double> topOil)
    {
        lock (_gate)
        {
            var hours = RestorationHorizon.TotalHours;
            _allowances.Clear();
            foreach (var (s, oil) in topOil)
            {
                if (s < 0 || s >= Model.Substations.Count) continue;
                var loading = _flow.SubstationLoadingPercent[s];
                _allowances[s] = new(s, oil, loading, Math.Round(TransformerAgeing.Allowed(oil, loading / 100, hours, ThermalOf(Model.Substations[s].Bus, TransformerThermal.Power)) * 100), _now);
            }
            if (_now - _outlookAt >= OutlookEvery || _outlookAt > _now || !_outlooks.Keys.ToHashSet().SetEquals(_allowances.Keys)
                || _outlooks.Values.Any(o => Math.Abs(o.TopOilNow - _allowances[o.Substation].TopOil) > OilChange))
            {
                _outlookAt = _now;
                StudyOutlooks();
                UpdateAlarms();
                Snapshot = BuildSnapshot();
            }
        }
    }

    /// <summary>
    /// The loading of each transformer hour by hour: what it carries now, scaled by how the forecast demand of the stations it
    /// supplies now grows or falls. Solar is left out of the forecast, so the evening comes out as it is and noon a little high.
    /// </summary>
    private void StudyOutlooks()
    {
        _outlooks.Clear();
        if (_allowances.Count == 0) return;
        var outlook = Outlook();
        var hours = (int)TransformerOutlook.Horizon.TotalHours;
        var forecasts = Enumerable.Range(1, hours).Select(h => outlook.Peak(_now.AddHours(h), TimeSpan.Zero).Kw).ToList();
        foreach (var a in _allowances.Values)
        {
            var buses = Model.Buses.Where(b => _topology.IsLive(b.Index) && _topology.NodeSubstation[b.Index] == a.Substation).Select(b => b.Index).ToList();
            var now = buses.Sum(b => _demand[b]);
            var loadings = new List<double> { a.LoadingPercent };
            foreach (var kw in forecasts) loadings.Add(now > 0 ? a.LoadingPercent * buses.Sum(b => kw[b]) / now : a.LoadingPercent);
            _outlooks[a.Substation] = TransformerOutlook.Study(a.Substation, a.TopOil, _now, loadings, ThermalOf(Model.Substations[a.Substation].Bus, TransformerThermal.Power));
        }
    }

    private void ThermalAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var o in _outlooks.Values)
        {
            if (o.Over is not { } over) continue;
            var name = Model.Substations[o.Substation].Name;
            var when = over.At <= _now ? L("već sada") : over.At.Date == _now.Date ? L($"oko {over.At:HH:mm}") : L($"sutra oko {over.At:HH:mm}");
            current[$"thermal:{o.Substation}"] = (o.Emergency ? Severity.Critical : Severity.Warning,
                L($"Transformator {name}: po prognozi potrošnje {when} prelazi dozvoljenu temperaturu (namotaj do {o.Hottest.HotSpot:0} °C, ulje {o.Hottest.TopOil:0} °C). Prebaci deo potrošnje na vreme."));
        }
    }

    private double[]? TransformerAllowed()
    {
        if (_allowances.Count == 0) return null;
        var allowed = Enumerable.Repeat(100.0, Model.Substations.Count).ToArray();
        foreach (var a in _allowances.Values) allowed[a.Substation] = a.Percent;
        return allowed;
    }

    /// <summary>A plan that counts on a transformer beyond or below its rating says so.</summary>
    private SwitchingPlan WithAllowance(SwitchingPlan plan, PlanConditions conditions)
    {
        if (conditions.TransformerAllowed is not { } allowed) return plan;
        var notes = plan.Substations.Where(s => s < allowed.Length && Math.Abs(allowed[s] - 100) >= 1)
            .Select(s => L($"Transformator {Model.Substations[s].Name} sme narednih {RestorationHorizon.TotalHours:0} h do {allowed[s]:0}% po temperaturi ulja.")).ToList();
        return notes.Count == 0 ? plan : plan with { Note = string.Join(" ", new[] { plan.Note }.Concat(notes).Where(n => !string.IsNullOrEmpty(n))) };
    }
}
