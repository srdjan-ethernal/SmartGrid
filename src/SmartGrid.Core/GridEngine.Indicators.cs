namespace SmartGrid.Core;

// Fault indicators in the stations, from small sensors outside SCADA. A station whose indicator saw the fault current
// has the fault behind it; one that reported after the fault that it saw nothing has not. They narrow the suspected
// section between the remote switches, so that crews look in less of the feeder.
public sealed partial class GridEngine
{
    /// <summary>An indicator that switched on this long before the trip counts: the clocks of the sensors are not exact.</summary>
    public static readonly TimeSpan StationIndicatorBefore = TimeSpan.FromMinutes(2);
    /// <summary>Reporting "nothing seen" counts only when it comes this long after the trip, so that the indicator had time to switch.</summary>
    public static readonly TimeSpan StationSilentAfter = TimeSpan.FromSeconds(30);

    private sealed record StationIndicator(bool On, DateTime ChangedAt, DateTime ReportedAt, DateTime ReportUtc);

    private readonly Dictionary<int, StationIndicator> _stationIndicators = [];
    // Simulation only: the stations the fault current of each fault went through.
    private readonly Dictionary<int, HashSet<int>> _passage = [];

    private const string ZoneNarrowed = "indikatori u stanicama su suzili zonu kvara";

    /// <summary>
    /// The indicators of the stations whose sensors report now: whether each is on, and when its sensor reported last (UTC,
    /// as it came). A station left out has no working indicator. The times of the engine are taken at receipt.
    /// </summary>
    public void SetStationIndicators(IReadOnlyDictionary<int, (bool On, DateTime ReportUtc)> indicators)
    {
        bool changed;
        lock (_gate)
        {
            if (_retired) return;
            foreach (var bus in _stationIndicators.Keys.Where(b => !indicators.ContainsKey(b)).ToList()) _stationIndicators.Remove(bus);
            foreach (var (bus, (on, utc)) in indicators)
            {
                if (bus < 0 || bus >= Model.Buses.Count) continue;
                if (!_stationIndicators.TryGetValue(bus, out var old)) _stationIndicators[bus] = new(on, _now, _now, utc);
                else if (old.On != on || old.ReportUtc != utc) _stationIndicators[bus] = new(on, old.On == on ? old.ChangedAt : _now, _now, utc);
            }
            changed = ReviewStationZones();
            if (changed)
            {
                _revision++;
                UpdateAlarms();
                Snapshot = BuildSnapshot();
            }
        }
        if (changed) Publish();
    }

    /// <summary>Simulation: the stations through which the current of a fault that is not yet repaired went, so that their indicators are on.</summary>
    public IReadOnlySet<int> FaultPassage()
    {
        lock (_gate)
        {
            if (IsLive) return new HashSet<int>();
            var open = _faults.Select(f => f.Id).ToHashSet();
            foreach (var id in _passage.Keys.Where(id => !open.Contains(id)).ToList()) _passage.Remove(id);
            return _passage.Values.SelectMany(p => p).ToHashSet();
        }
    }

    private void NotePassage(int faultId, IEnumerable<int> path) =>
        _passage[faultId] = [.. path.Select(sw => Model.Switches[sw].Bus).Where(b => !Model.Buses[b].IsSource)];

    private bool ReviewStationZones()
    {
        var any = false;
        for (var i = 0; i < _faults.Count; i++)
        {
            var fault = _faults[i];
            if (fault.Stage != FaultStage.Suspected || fault.Entry < 0) continue;
            var (zone, entry, evidence) = NarrowByStations(fault.Nodes, fault.Entry, fault.OccurredAt);
            if (zone.SetEquals(fault.Nodes)) continue;
            Forget(fault.Nodes);
            Touch(zone.Union(fault.Nodes));
            _faults[i] = fault with { Nodes = zone, Entry = entry };
            Log(Flisr, $"Indikatori kvara u stanicama su suzili zonu kvara: {evidence}.", Severity.Warning);
            PlanAfterFault(_faults[i], ZoneNarrowed, execute: false, fault.Nodes);
            any = true;
        }
        return any;
    }

    /// <summary>
    /// The part of a suspected section that the station indicators leave. The section is a tree from its entry, the node
    /// right behind the last switch that saw the fault current. Indicators that contradict each other change nothing.
    /// </summary>
    private (HashSet<int> Zone, int Entry, string Evidence) NarrowByStations(HashSet<int> zone, int entry, DateTime occurredAt)
    {
        if (entry < 0 || !zone.Contains(entry) || _stationIndicators.Count == 0) return (zone, entry, "");
        var parent = new Dictionary<int, int> { [entry] = -1 };
        var order = new List<int> { entry };
        for (var k = 0; k < order.Count; k++)
            foreach (var sw in Model.SwitchesAt(order[k]))
            {
                if (sw >= Model.Switches.Count) continue;
                var next = Model.OtherNode(sw, order[k]);
                if (zone.Contains(next) && parent.TryAdd(next, order[k])) order.Add(next);
            }
        var depth = new Dictionary<int, int>();
        foreach (var n in order) depth[n] = parent[n] < 0 ? 0 : depth[parent[n]] + 1;
        HashSet<int> Below(int top)
        {
            var below = new HashSet<int> { top };
            foreach (var n in order) if (parent[n] >= 0 && below.Contains(parent[n])) below.Add(n);
            return below;
        }
        var saw = _stationIndicators.Where(x => parent.ContainsKey(x.Key) && x.Value.On && x.Value.ChangedAt >= occurredAt - StationIndicatorBefore).Select(x => x.Key).ToList();
        var silent = _stationIndicators.Where(x => parent.ContainsKey(x.Key) && !x.Value.On && x.Value.ReportedAt >= occurredAt + StationSilentAfter).Select(x => x.Key).ToList();
        if (saw.Count == 0 && silent.Count == 0) return (zone, entry, "");

        var (result, top) = (zone.Where(parent.ContainsKey).ToHashSet(), entry);
        if (saw.Count > 0)
        {
            var deepest = saw.MaxBy(b => depth[b]);
            var chain = new HashSet<int>();
            for (var n = deepest; n >= 0; n = parent[n]) chain.Add(n);
            // Fault current goes along one way only: an indicator off that way means one of them is wrong.
            if (!saw.All(chain.Contains)) return (zone, entry, "");
            (result, top) = (Below(deepest), deepest);
        }
        foreach (var c in silent.Where(result.Contains))
        {
            if (c == top && saw.Count > 0) return (zone, entry, "");
            result.ExceptWith(Below(c));
        }
        if (result.Count == 0 || !result.Contains(top)) return (zone, entry, "");
        string Names(IEnumerable<int> buses) => string.Join(", ", buses.OrderBy(b => depth[b]).Select(b => Model.Buses[b].Id));
        var evidence = string.Join("; ", new[]
        {
            saw.Count > 0 ? $"struja kvara je prošla kroz {Names(saw)}" : null,
            silent.Count > 0 ? $"nije prošla kroz {Names(silent)}" : null,
        }.Where(t => t is not null));
        return (result, top, evidence);
    }
}
