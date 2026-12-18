namespace SmartGrid.Core;

/// <summary>What a transformer of a substation may carry, from the temperature of its oil.</summary>
/// <param name="Percent">For the hours of a restoration, in percent of the rating.</param>
public sealed record TransformerAllowance(int Substation, double TopOil, double LoadingPercent, double Percent, DateTime At);

public sealed partial class GridEngine
{
    private readonly Dictionary<int, TransformerAllowance> _allowances = [];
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
                _allowances[s] = new(s, oil, loading, Math.Round(TransformerAgeing.Allowed(oil, loading / 100, hours) * 100), _now);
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
            _outlooks[a.Substation] = TransformerOutlook.Study(a.Substation, a.TopOil, _now, loadings);
        }
    }

    private void ThermalAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var o in _outlooks.Values)
        {
            if (o.Over is not { } over) continue;
            var name = Model.Substations[o.Substation].Name;
            var when = over.At <= _now ? "već sada" : over.At.Date == _now.Date ? $"oko {over.At:HH:mm}" : $"sutra oko {over.At:HH:mm}";
            current[$"thermal:{o.Substation}"] = (o.Emergency ? Severity.Critical : Severity.Warning,
                $"Transformator {name}: po prognozi potrošnje {when} prelazi dozvoljenu temperaturu (namotaj do {o.Hottest.HotSpot:0} °C, ulje {o.Hottest.TopOil:0} °C). Prebaci deo potrošnje na vreme.");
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
            .Select(s => $"Transformator {Model.Substations[s].Name} sme narednih {RestorationHorizon.TotalHours:0} h do {allowed[s]:0}% po temperaturi ulja.").ToList();
        return notes.Count == 0 ? plan : plan with { Note = string.Join(" ", new[] { plan.Note }.Concat(notes).Where(n => !string.IsNullOrEmpty(n))) };
    }
}
