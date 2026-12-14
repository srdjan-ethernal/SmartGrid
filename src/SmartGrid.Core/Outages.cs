namespace SmartGrid.Core;

public enum OutageOrigin
{
    /// <summary>The protection opened a breaker.</summary>
    Trip,
    /// <summary>Somebody opened a switch, remotely or on site.</summary>
    Switching,
    /// <summary>Known only from customers, because the fault is in the low-voltage network.</summary>
    Reported,
}

/// <summary>One station without supply, from one moment to another.</summary>
public sealed record Interruption(string Station, string Name, int Customers, DateTime From, DateTime? To = null);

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

/// <summary>Reliability of supply in one period.</summary>
public static class OutageStatistics
{
    public static Reliability Compute(IEnumerable<Interruption> interruptions, int totalCustomers, DateTime now, double energyKwh = 0)
    {
        double minutes = 0;
        long sustained = 0, momentary = 0;
        foreach (var i in interruptions)
        {
            var duration = (i.To ?? now) - i.From;
            if (duration > GridEngine.SustainedInterruption)
            {
                sustained += i.Customers;
                minutes += i.Customers * duration.TotalMinutes;
            }
            // One that has just begun may still become a long one.
            else if (i.To is not null) momentary += i.Customers;
        }
        return new Reliability(totalCustomers, minutes, sustained, momentary, energyKwh);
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
        if (model.Buses.FirstOrDefault(b => Same(b.Id)) is { } bus) return new(ElementKind.Station, bus.Index, bus.Id, $"{(bus.IsSource ? "Napojna TS" : "TS")} {bus.Id}");
        if (model.Branches.FirstOrDefault(b => Same(b.Id)) is { } branch) return new(ElementKind.Section, branch.Index, branch.Id, $"Deonica {branch.Id}");
        return model.Switches.FirstOrDefault(s => s.IsOperable && Same(s.Id)) is { } sw ? new(ElementKind.Switch, sw.Index, sw.Id, $"Aparat {sw.Id}") : null;
    }

    /// <summary>All elements by identifier, for work on many of them. Agrees with <see cref="Find"/>.</summary>
    public static IReadOnlyDictionary<string, GridElement> ByIdentifier(GridModel model)
    {
        var index = new Dictionary<string, GridElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in model.Buses) index.TryAdd(b.Id, new(ElementKind.Station, b.Index, b.Id, $"{(b.IsSource ? "Napojna TS" : "TS")} {b.Id}"));
        foreach (var b in model.Branches) index.TryAdd(b.Id, new(ElementKind.Section, b.Index, b.Id, $"Deonica {b.Id}"));
        foreach (var s in model.Switches.Where(s => s.IsOperable)) index.TryAdd(s.Id, new(ElementKind.Switch, s.Index, s.Id, $"Aparat {s.Id}"));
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
