namespace SmartGrid.Core;

/// <summary>What a transformer of a substation may carry, from the temperature of its oil.</summary>
/// <param name="Percent">For the hours of a restoration, in percent of the rating.</param>
public sealed record TransformerAllowance(int Substation, double TopOil, double LoadingPercent, double Percent, DateTime At);

public sealed partial class GridEngine
{
    private readonly Dictionary<int, TransformerAllowance> _allowances = [];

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
