namespace SmartGrid.Core;

// Demand by the hour: written down for every feeder while it is measured, and used for planning once there is a forecast.
public sealed partial class GridEngine
{
    /// <summary>Samples come every 5 minutes. An hour with fewer is not worth keeping.</summary>
    private const int EnoughSamples = 9;

    private readonly List<LoadHour> _unsavedLoad = [];
    private OpenLoadHour? _openHour;
    private DemandOutlook.Map? _forecast;
    private int[]? _feederOf;

    /// <summary>By station, the feeder that supplies it in the normal state, -1 when there is none.</summary>
    private int[] FeederOf
    {
        get
        {
            if (_feederOf is not null) return _feederOf;
            var normal = _normal ??= Topology.Trace(Model, Model.NormalState());
            return _feederOf = [.. Model.Buses.Select(b => normal.NodeFeeder[b.Index])];
        }
    }

    public LoadForecast? Forecast { get { lock (_gate) return _forecast?.Source; } }

    /// <summary>From now on the demand in plans rests on this. Null for the usual curves.</summary>
    public void SetForecast(LoadForecast? forecast)
    {
        lock (_gate) _forecast = forecast is null ? null : new(Model, FeederOf, forecast);
    }

    private DemandOutlook Outlook() => new(Model, _now, _field?.LoadScale ?? _training?.Load, _forecast, _demand);

    /// <summary>What the feeder is expected to use by the usual curves alone, for comparison.</summary>
    public double[] UsualKw(int feeder, IEnumerable<DateTime> times)
    {
        List<Bus> stations;
        lock (_gate) stations = [.. Model.Buses.Where(b => FeederOf[b.Index] == feeder)];
        return [.. times.Select(t => stations.Sum(b => b.PeakKw * Demand.Factor(b.Profile, t)))];
    }

    private static SwitchingPlan WithBasis(GridModel model, SwitchingPlan plan, DemandOutlook outlook, Topology normal) => plan with
    {
        Demand = outlook.Basis(plan.Steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) })
            .Concat(plan.Core).Select(n => normal.NodeFeeder[n])),
    };

    /// <summary>
    /// What every feeder uses, as if the network were in its normal state. Left out are feeders with a part without supply,
    /// and with equipment also those that nobody measures: the usual curves must not teach the forecast.
    /// </summary>
    private void RecordLoad()
    {
        var hour = new DateTime(_now.Ticks - _now.Ticks % TimeSpan.TicksPerHour, _now.Kind);
        if (_openHour is { } open && (open.Time != hour || open.Sum.Length != Model.Feeders.Count))
        {
            if (open.Count.Any(c => c >= EnoughSamples))
                _unsavedLoad.Add(new(open.Time, [.. open.Count.Select((c, f) => c >= EnoughSamples ? Math.Round(open.Sum[f] / c, 1) : (double?)null)]));
            _openHour = null;
        }
        var (sum, known) = (new double[Model.Feeders.Count], new bool[Model.Feeders.Count]);
        var unknown = new bool[Model.Feeders.Count];
        foreach (var b in Model.Buses)
        {
            if (FeederOf[b.Index] is not (>= 0 and var f)) continue;
            sum[f] += _demand[b.Index];
            known[f] = true;
            if (!_topology.IsLive(b.Index) || (IsLive && !IsMeasured(_topology.NodeFeeder[b.Index]))) unknown[f] = true;
        }
        _openHour ??= new(hour, new double[Model.Feeders.Count], new int[Model.Feeders.Count]);
        for (var f = 0; f < sum.Length; f++)
            if (known[f] && !unknown[f]) (_openHour.Sum[f], _openHour.Count[f]) = (_openHour.Sum[f] + sum[f], _openHour.Count[f] + 1);
    }

    private bool IsMeasured(int feeder) => _flow.Converged && feeder >= 0
        && (_field!.FeederKw[feeder] is not null || _field.CurrentA[Model.Switches[Model.Feeders[feeder].HeadSwitch].Branch] is not null);

    /// <summary>A copy, because the hour goes on while the state is being written.</summary>
    private OpenLoadHour? OpenHour() => _openHour is { } open ? new(open.Time, [.. open.Sum], [.. open.Count]) : null;
}
