namespace SmartGrid.Core;

// Alarms that other parts of the system find, such as the sensors in the stations. They go into the same list as the alarms
// of the network, with the same confirmation and record.
public sealed partial class GridEngine
{
    private readonly Dictionary<string, IReadOnlyDictionary<string, (Severity Severity, string Text)>> _outside = [];

    /// <summary>Replaces every alarm of this source; its keys get the source in front. Shown at once, also while the simulation stands.</summary>
    public void SetOutsideAlarms(string source, IReadOnlyDictionary<string, (Severity Severity, string Text)> alarms)
    {
        lock (_gate)
        {
            if (_retired) return;
            if (_outside.TryGetValue(source, out var before) && before.Count == alarms.Count
                && alarms.All(a => before.TryGetValue(a.Key, out var b) && b == a.Value)) return;
            _outside[source] = alarms;
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
    }

    private void OutsideAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        foreach (var (source, alarms) in _outside)
            foreach (var (key, alarm) in alarms)
                current[$"{source}:{key}"] = alarm;
    }
}
