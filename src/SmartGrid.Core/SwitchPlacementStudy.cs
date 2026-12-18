namespace SmartGrid.Core;

/// <summary>How long customers wait, by the way they get supply back.</summary>
public sealed record OutageTimes(double RemoteMinutes = 3, double CrewMinutes = 60, double RepairMinutes = 240);

/// <param name="Most">How many places to propose.</param>
/// <param name="FaultsPerKm">Faults a year per km of cable or line, where the history of a section is not known.</param>
/// <param name="RemoteCost">Remote control of a switch that is there already: motor drive, RTU, communication.</param>
/// <param name="NewSwitchCost">A new remote switch where a cable has none, such as a new cell of a ring main unit.</param>
public sealed record PlacementOptions(int Most = 10, double FaultsPerKm = 0.1, double RemoteCost = 6_000, double NewSwitchCost = 15_000)
{
    public OutageTimes Times { get; init; } = new();
}

public enum PlacementKind
{
    /// <summary>A switch that is operated by hand gets remote control.</summary>
    Remote,
    /// <summary>A cable end without a switch gets a new remote one.</summary>
    NewSwitch,
}

/// <param name="SavedMinutes">Customer minutes without supply a year that it saves, with the places chosen before it.</param>
/// <param name="Saidi">The same divided by all customers: minutes a year less for the average customer.</param>
public sealed record SwitchPlacement(int Rank, PlacementKind Kind, string Switch, string Station, string Branch, string Feeder, bool Tie,
    double SavedMinutes, double Saidi, double Cost)
{
    /// <summary>Saved customer minutes a year for every 1.000 of money.</summary>
    public double Worth => Cost > 0 ? SavedMinutes / Cost * 1000 : 0;
}

/// <param name="MinutesBefore">Expected customer minutes without supply a year from faults on the feeders, as the network is.</param>
/// <param name="Candidates">Places that were tried.</param>
public sealed record PlacementResult(DateTime From, PlacementOptions Options, int Customers, double MinutesBefore, int Candidates, IReadOnlyList<SwitchPlacement> Chosen)
{
    public double MinutesAfter => MinutesBefore - Chosen.Sum(c => c.SavedMinutes);
    public double SaidiBefore => Customers > 0 ? MinutesBefore / Customers : 0;
    public double SaidiAfter => Customers > 0 ? MinutesAfter / Customers : 0;
    public double Cost => Chosen.Sum(c => c.Cost);
}

/// <summary>
/// Where new remote control pays most. Every fault of a section is weighed by how often that section fails, and by how long its
/// customers wait: the faulty section until the repair, the rest of the feeder as N-1 finds it, by remote control, by a crew, or
/// until the repair. Then, one at a time, the place that saves most customer minutes for its cost is chosen, and the rest are
/// weighed again with it in place.
/// </summary>
public static class SwitchPlacementStudy
{
    private static readonly ParallelOptions Half = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <param name="history">Own faults a year by section id. A section that has failed more often than its length says counts so.</param>
    public static PlacementResult Run(GridModel model, PlanConditions conditions, DateTime from, PlacementOptions options,
        IReadOnlyDictionary<string, double>? history = null, Action<int, int>? progress = null)
    {
        double Rate(GridModel m, HashSet<int> nodes) => nodes.Where(m.IsBranchNode).Select(m.BranchOfNode).Distinct()
            .Sum(b => Math.Max(m.Branches[b].LengthKm * options.FaultsPerKm, history?.GetValueOrDefault(m.Branches[b].Id) ?? 0));

        var normal = Topology.Trace(model, model.NormalState());
        var all = model.Feeders.Select(f => f.Index).ToHashSet();
        var minutes = Minutes(model, conditions, from, all, options.Times, Rate);
        var before = minutes.Values.Sum();
        var candidates = Candidates(model, normal).ToList();
        var gains = new Dictionary<int, double>();
        var chosen = new List<SwitchPlacement>();
        var work = model;
        var stale = candidates.Select(c => c.Switch).ToHashSet();
        var (done, total) = (0, candidates.Count * 2);
        for (var rank = 1; rank <= options.Most; rank++)
        {
            var pending = candidates.Where(c => stale.Contains(c.Switch)).ToList();
            var found = new double[pending.Count];
            Parallel.For(0, pending.Count, Half, i =>
            {
                var c = pending[i];
                var trial = With(work, c);
                var after = Minutes(trial, conditions, from, c.Reach, options.Times, Rate);
                found[i] = c.Reach.Sum(f => minutes[f] - after.GetValueOrDefault(f));
                progress?.Invoke(Math.Min(total - 1, Interlocked.Increment(ref done)), total);
            });
            for (var i = 0; i < pending.Count; i++) gains[pending[i].Switch] = found[i];
            stale.Clear();
            var best = candidates.Where(c => gains[c.Switch] > 1e-6).MaxBy(c => gains[c.Switch] / Cost(c));
            if (best is null) break;
            work = With(work, best);
            minutes = Minutes(work, conditions, from, all, options.Times, Rate);
            var sw = model.Switches[best.Switch];
            chosen.Add(new(rank, best.Kind, sw.Id, model.Buses[sw.Bus].Name, model.Branches[sw.Branch].Id,
                string.Join(" / ", best.Feeders.Order().Select(f => model.Feeders[f].Id)), best.Tie, gains[best.Switch],
                model.TotalCustomers > 0 ? gains[best.Switch] / model.TotalCustomers : 0, Cost(best)));
            candidates.Remove(best);
            gains.Remove(best.Switch);
            // Only places that share a feeder with the chosen one are worth something else now.
            foreach (var c in candidates.Where(c => c.Reach.Overlaps(best.Reach))) stale.Add(c.Switch);
        }
        progress?.Invoke(total, total);
        return new(from, options, model.TotalCustomers, before, candidates.Count + chosen.Count, chosen);

        double Cost(Candidate c) => c.Kind == PlacementKind.Remote ? options.RemoteCost : options.NewSwitchCost;
    }

    /// <param name="Feeders">Where it stands.</param>
    /// <param name="Reach">Whose faults it may change: the same and their neighbours.</param>
    private sealed record Candidate(int Switch, PlacementKind Kind, HashSet<int> Feeders, HashSet<int> Reach, bool Tie);

    /// <summary>
    /// Switches operated by hand and cable ends without a switch, on feeders that have supply; the feeder head and couplers are left
    /// out. A place matters for its own feeder and for the feeders that may take over its load or give theirs to it, through an open point.
    /// </summary>
    private static IEnumerable<Candidate> Candidates(GridModel model, Topology normal)
    {
        var heads = model.Feeders.Select(f => f.HeadSwitch).ToHashSet();
        var near = model.Feeders.ToDictionary(f => f.Index, f => new HashSet<int>());
        foreach (var s in model.Switches.Where(s => !s.NormallyClosed))
            if (normal.NodeFeeder[s.Bus] is >= 0 and var a && normal.NodeFeeder[model.BranchNode(s.Branch)] is >= 0 and var b && a != b)
            { near[a].Add(b); near[b].Add(a); }
        foreach (var s in model.Switches)
        {
            if (s.Remote && s.IsOperable || heads.Contains(s.Index) || model.Branches[s.Branch].Coupler || model.Buses[s.Bus].IsSource) continue;
            var feeders = new HashSet<int>();
            if (normal.NodeFeeder[s.Bus] is >= 0 and var a) feeders.Add(a);
            if (normal.NodeFeeder[model.BranchNode(s.Branch)] is >= 0 and var b) feeders.Add(b);
            if (feeders.Count == 0) continue;
            var reach = feeders.Concat(feeders.SelectMany(f => near[f])).ToHashSet();
            yield return new(s.Index, s.IsOperable ? PlacementKind.Remote : PlacementKind.NewSwitch, feeders, reach, !s.NormallyClosed);
        }
    }

    private static GridModel With(GridModel model, Candidate c) => model.WithSwitches([.. model.Switches.Select(s => s.Index != c.Switch ? s
        : s with { Remote = true, Kind = s.Kind == SwitchKind.Fixed ? SwitchKind.LoadBreak : s.Kind })]);

    /// <summary>Expected customer minutes without supply a year from faults in these feeders, by feeder.</summary>
    public static Dictionary<int, double> Minutes(GridModel model, PlanConditions conditions, DateTime from, IReadOnlySet<int> feeders, OutageTimes times,
        Func<GridModel, HashSet<int>, double> rate)
    {
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var minutes = feeders.ToDictionary(f => f, _ => 0.0);
        var areas = new NetworkAreas(model, normal);
        foreach (var (feeder, nodes) in ContingencyStudy.Sections(model, normal))
        {
            if (!feeders.Contains(feeder)) continue;
            var lambda = rate(model, nodes);
            if (lambda <= 0) continue;
            if (ContingencyStudy.One(model, closed, normal, conditions, from, feeder, nodes, areas) is not { } c) continue;
            minutes[feeder] += lambda * Minutes(c, times);
        }
        return minutes;
    }

    /// <summary>Customer minutes without supply after one fault.</summary>
    public static double Minutes(Contingency c, OutageTimes times)
    {
        var remote = Math.Max(0, c.CustomersOff - c.CustomersInSection - c.WaitRemote);
        return c.CustomersInSection * times.RepairMinutes + remote * times.RemoteMinutes
            + (c.WaitRemote - c.WaitCrew) * times.CrewMinutes + c.WaitCrew * times.RepairMinutes;
    }
}
