namespace SmartGrid.Core;

public enum OutageOrigin
{
    /// <summary>The protection opened a breaker.</summary>
    Trip,
    /// <summary>Somebody opened a switch, remotely or on site.</summary>
    Switching,
    /// <summary>Known only from customers and their meters, because the fault is in the low-voltage network.</summary>
    Reported,
}

/// <summary>One station without supply, from one moment to another.</summary>
/// <param name="LowVoltage">Only some customers of the station, because of a fault behind its transformer.</param>
public sealed record Interruption(string Station, string Name, int Customers, DateTime From, DateTime? To = null, bool LowVoltage = false);

/// <summary>
/// Everything that happened to the customers because of one event. Stations are kept by identifier,
/// so an outage outlives the network model in which it began.
/// </summary>
/// <param name="Device">The switch whose opening started it.</param>
/// <param name="Section">The faulty section, once it has been found.</param>
/// <param name="FaultId">The fault behind it, 0 when there is none.</param>
/// <param name="Version">Grows with every change.</param>
public sealed record Outage(Guid Id, OutageOrigin Origin, string Device, string Feeder, DateTime StartedAt, DateTime? EndedAt,
    IReadOnlyList<Interruption> Stations, int FaultId = 0, string? Section = null, DateTime? RepairedAt = null, double EnergyKwh = 0, int Version = 1)
{
    public int CustomersOut => Stations.Where(s => s.To is null).Sum(s => s.Customers);
}

/// <summary>What one interruption adds to the figures.</summary>
/// <param name="Repeated">Customers of this interruption who were already without supply, so they are counted with the earlier one.</param>
public readonly record struct InterruptionShare(double CustomerMinutes, long Sustained, long Momentary, int Repeated);

/// <summary>Reliability of supply in one period.</summary>
public static class OutageStatistics
{
    public static Reliability Compute(IEnumerable<Interruption> interruptions, int totalCustomers, DateTime now, double energyKwh = 0) =>
        Sum(Shares([.. interruptions], now), totalCustomers, energyKwh);

    public static Reliability Sum(IEnumerable<InterruptionShare> shares, int totalCustomers, double energyKwh)
    {
        double minutes = 0;
        long sustained = 0, momentary = 0;
        foreach (var s in shares)
        {
            minutes += s.CustomerMinutes;
            sustained += s.Sustained;
            momentary += s.Momentary;
        }
        return new Reliability(totalCustomers, minutes, sustained, momentary, energyKwh);
    }

    /// <summary>
    /// The share of every interruption, in the same order. When customers without supply because of a low-voltage fault
    /// are also in a station that loses supply, it is for them one interruption, from the first moment to the last.
    /// It belongs to the event that came first, and every minute to the event that was the first to cause it.
    /// </summary>
    public static InterruptionShare[] Shares(IReadOnlyList<Interruption> all, DateTime now)
    {
        DateTime End(int i) => all[i].To ?? now;
        var customers = all.Select(i => i.Customers).ToArray();
        var shares = new InterruptionShare[all.Count];
        // An interruption that has just begun may still become a long one, so it is in neither group yet.
        void Add(int i, int count, double minutes, bool first, bool sustained, bool ended) => shares[i] = new(
            shares[i].CustomerMinutes + (sustained ? count * minutes : 0),
            shares[i].Sustained + (first && sustained ? count : 0),
            shares[i].Momentary + (first && !sustained && ended ? count : 0),
            shares[i].Repeated + (first ? 0 : count));

        foreach (var station in Enumerable.Range(0, all.Count).GroupBy(i => all[i].Station).Where(g => g.Any(i => all[i].LowVoltage)))
        {
            var whole = station.Where(i => !all[i].LowVoltage).ToList();
            foreach (var low in station.Where(i => all[i].LowVoltage))
            {
                var together = whole.Where(i => all[i].From <= End(low) && End(i) >= all[low].From).Append(low).OrderBy(i => all[i].From).ToList();
                if (together.Count == 1) continue;
                var count = all[low].Customers;
                var reached = all[together[0]].From;
                var pieces = new List<(int Index, double Minutes)>();
                foreach (var i in together)
                {
                    var from = all[i].From > reached ? all[i].From : reached;
                    pieces.Add((i, Math.Max(0, (End(i) - from).TotalMinutes)));
                    if (End(i) > reached) reached = End(i);
                    customers[i] = Math.Max(0, customers[i] - count);
                }
                var sustained = reached - all[together[0]].From > GridEngine.SustainedInterruption;
                var ended = together.All(i => all[i].To is not null);
                for (var k = 0; k < pieces.Count; k++) Add(pieces[k].Index, count, pieces[k].Minutes, k == 0, sustained, ended);
            }
        }
        for (var i = 0; i < all.Count; i++)
        {
            var duration = End(i) - all[i].From;
            if (customers[i] > 0) Add(i, customers[i], duration.TotalMinutes, true, duration > GridEngine.SustainedInterruption, all[i].To is not null);
        }
        return shares;
    }
}

/// <param name="Switch">The last switch that all of them have in common, -1 when only one station is concerned.</param>
/// <param name="StationsBehind">All stations supplied through that switch.</param>
public sealed record CallCluster(int Feeder, int Switch, IReadOnlyList<int> Stations, int Calls, int StationsBehind, int CustomersBehind);

/// <summary>Looks for a common reason behind calls from stations that should have supply.</summary>
public static class CallAnalysis
{
    /// <summary>So many calls from one station are no longer somebody's own fuse.</summary>
    public const int CallsForStation = 3;

    /// <summary>
    /// The low-voltage feeder where the fault most likely is: the only one with enough calls, or the one that all of them
    /// are on. Empty when several feeders are concerned, which points to the station itself, or when too little is known.
    /// </summary>
    public static string LikelyLowFeeder(IEnumerable<KeyValuePair<string, int>> countByFeeder)
    {
        var all = countByFeeder.ToList();
        var enough = all.Where(f => f.Key != "" && f.Value >= CallsForStation).ToList();
        return enough is [var only] ? only.Key : enough.Count == 0 && all is [var single] ? single.Key : "";
    }

    public static IReadOnlyList<CallCluster> Suspect(GridModel model, Topology topology, IReadOnlyDictionary<int, int> callsByStation)
    {
        var result = new List<CallCluster>();
        foreach (var group in callsByStation.Where(c => topology.NodeFeeder[c.Key] >= 0).GroupBy(c => topology.NodeFeeder[c.Key]))
        {
            var stations = group.Select(c => c.Key).Order().ToList();
            var calls = group.Sum(c => c.Value);
            if (stations.Count == 1)
            {
                if (calls >= CallsForStation) result.Add(new(group.Key, -1, stations, calls, 1, model.Buses[stations[0]].Customers));
                continue;
            }
            var paths = stations.Select(s => topology.PathToSource(model, s).Reverse().ToList()).ToList();
            var common = -1;
            for (var i = 0; i < paths.Min(p => p.Count) && paths.All(p => p[i] == paths[0][i]); i++) common = paths[0][i];
            if (common < 0) continue;
            var behind = Behind(model, topology, common);
            result.Add(new(group.Key, common, stations, calls, behind.Count, behind.Sum(b => model.Buses[b].Customers)));
        }
        return [.. result.OrderByDescending(c => c.Calls)];
    }

    /// <summary>Stations supplied through the switch.</summary>
    private static List<int> Behind(GridModel model, Topology topology, int sw)
    {
        var below = new bool[model.NodeCount];
        var stations = new List<int>();
        foreach (var node in topology.Order) // parents come first
        {
            var parent = topology.ParentSwitch[node];
            if (parent < 0) continue;
            below[node] = parent == sw || below[model.OtherNode(parent, node)];
            if (below[node] && !model.IsBranchNode(node)) stations.Add(node);
        }
        return stations;
    }
}

public enum ElementKind { Station, Section, Switch }

/// <summary>A place in the network where people can work.</summary>
public sealed record GridElement(ElementKind Kind, int Index, string Id, string Name)
{
    public static GridElement? Find(GridModel model, string? text)
    {
        var id = text?.Trim();
        if (string.IsNullOrEmpty(id)) return null;
        bool Same(string other) => string.Equals(other, id, StringComparison.OrdinalIgnoreCase);
        if (model.Buses.FirstOrDefault(b => Same(b.Id)) is { } bus) return new(ElementKind.Station, bus.Index, bus.Id, L($"{(bus.IsSource ? L("Napojna TS") : L("TS"))} {bus.Id}"));
        if (model.Branches.FirstOrDefault(b => Same(b.Id)) is { } branch) return new(ElementKind.Section, branch.Index, branch.Id, L($"Deonica {branch.Id}"));
        return model.Switches.FirstOrDefault(s => s.IsOperable && Same(s.Id)) is { } sw ? new(ElementKind.Switch, sw.Index, sw.Id, L($"Aparat {sw.Id}")) : null;
    }

    /// <summary>All elements by identifier, for work on many of them. Agrees with <see cref="Find"/>.</summary>
    public static IReadOnlyDictionary<string, GridElement> ByIdentifier(GridModel model)
    {
        var index = new Dictionary<string, GridElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in model.Buses) index.TryAdd(b.Id, new(ElementKind.Station, b.Index, b.Id, L($"{(b.IsSource ? L("Napojna TS") : L("TS"))} {b.Id}")));
        foreach (var b in model.Branches) index.TryAdd(b.Id, new(ElementKind.Section, b.Index, b.Id, L($"Deonica {b.Id}")));
        foreach (var s in model.Switches.Where(s => s.IsOperable)) index.TryAdd(s.Id, new(ElementKind.Switch, s.Index, s.Id, L($"Aparat {s.Id}")));
        return index;
    }

    /// <summary>Everything that has to be without voltage before somebody may touch this element.</summary>
    public HashSet<int> Nodes(GridModel model) => Kind switch
    {
        ElementKind.Station => model.SolidSection(Index),
        ElementKind.Section => model.SolidSection(model.BranchNode(Index)),
        _ => [.. model.SolidSection(model.Switches[Index].Bus), .. model.SolidSection(model.BranchNode(model.Switches[Index].Branch))],
    };

    /// <summary>The switches that separate the place of work from the rest of the network.</summary>
    public IReadOnlyList<int> Boundary(GridModel model)
    {
        var nodes = Nodes(model);
        return [.. nodes.SelectMany(model.SwitchesAt).Distinct().Where(sw => model.Switches[sw].IsOperable
            && nodes.Contains(model.Switches[sw].Bus) != nodes.Contains(model.BranchNode(model.Switches[sw].Branch))).Order()];
    }

    /// <summary>Stations that lose supply when this element is switched off in the normal state and nothing else is done.</summary>
    public IReadOnlyList<Bus> Affected(GridModel model)
    {
        var closed = model.NormalState();
        var before = Topology.Trace(model, closed);
        foreach (var sw in Boundary(model)) closed[sw] = false;
        // Inside the isolated part only a substation could still give supply, and then it is not isolated at all.
        var after = Topology.Trace(model, closed);
        return [.. model.Buses.Where(b => !b.IsSource && before.IsLive(b.Index) && !after.IsLive(b.Index))];
    }
}
