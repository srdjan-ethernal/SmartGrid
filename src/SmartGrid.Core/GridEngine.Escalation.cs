namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>Keys of alarms about work that is stuck, which the engine cannot see by itself.</summary>
    public const string StuckPrefix = "stuck:";

    /// <summary>Null until somebody has told the engine; until then the alarms it had keep standing.</summary>
    private Dictionary<string, (Severity Severity, string Text)>? _stuck;

    /// <summary>
    /// Alarms about outages, orders and planned works that take longer than they should. Each call gives the whole
    /// set: an alarm that is not in it any more stops, as any other alarm whose cause is gone.
    /// </summary>
    public void SetStuckAlarms(IReadOnlyDictionary<string, (Severity Severity, string Text)> alarms)
    {
        lock (_gate)
        {
            if (_retired) return;
            var next = alarms.ToDictionary(a => StuckPrefix + a.Key, a => a.Value);
            if (_stuck is { } now && now.Count == next.Count && now.All(a => next.TryGetValue(a.Key, out var v) && v == a.Value)) return;
            _stuck = next;
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    private void StuckAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (_stuck is { } stuck)
            foreach (var (key, alarm) in stuck) current[key] = alarm;
        else
            foreach (var alarm in _alarms.Values.Where(a => a.Active && a.Key.StartsWith(StuckPrefix, StringComparison.Ordinal)))
                current[alarm.Key] = (alarm.Severity, alarm.Text);
    }
}
