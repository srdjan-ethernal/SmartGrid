namespace SmartGrid.Core;

/// <summary>The place of work that a switching plan separates from the network.</summary>
/// <param name="Order">The work order in whose name the switches are banned once they are open.</param>
/// <param name="Ban">Text of the ban.</param>
/// <param name="Until">The limits were checked for the demand up to this time.</param>
public sealed record WorkPlace(string Element, int Order, string Ban, DateTime Until);

public sealed record WorkStep(string Switch, bool Close, bool Remote, string Reason);

/// <param name="Kw">Approved power.</param>
public sealed record WorkPlant(string Id, string Name, double Kw);

/// <param name="Minutes">Expected length of the interruption, without the work itself.</param>
public sealed record WorkStation(string Id, string Name, int Customers, double Minutes = 0);

/// <summary>
/// What has to be switched for a planned job and what it means for the customers. Everything is kept by identifier,
/// because it is written down days before the work and shown long after it.
/// </summary>
/// <param name="Bans">Switches around the place of work.</param>
/// <param name="Return">Switching back to the normal state after the work, as far as it is known today.</param>
/// <param name="Dark">Stations without supply for as long as the work lasts.</param>
/// <param name="Brief">Stations that lose supply only while they are moved to another feeder.</param>
public sealed record WorkProgram(string Element, DateTime From, DateTime To, IReadOnlyList<string> Bans,
    IReadOnlyList<WorkStep> Steps, IReadOnlyList<WorkStep> Return, IReadOnlyList<WorkStation> Dark, IReadOnlyList<WorkStation> Brief,
    double MaxLoading, double MinVoltage, double EnergyKwh, string? Note)
{
    /// <summary>Plants in the place of work. They have to be disconnected before anybody works there.</summary>
    public IReadOnlyList<WorkPlant> Plants { get; init; } = [];
    /// <summary>Small plants on roofs in the place of work. The system knows only their power together.</summary>
    public double RoofKwp { get; init; }
    /// <summary>See <see cref="SwitchingPlan.Production"/>.</summary>
    public ProductionCheck? Production { get; init; }
    /// <summary>See <see cref="SwitchingPlan.Protection"/>.</summary>
    public ProtectionCheck? Protection { get; init; }
    /// <summary>See <see cref="SwitchingPlan.Demand"/>.</summary>
    public DemandBasis? Demand { get; init; }

    public int CustomersDark => Dark.Sum(s => s.Customers);
    public int CustomersBrief => Brief.Sum(s => s.Customers);

    /// <summary>The same switching with the same consequences, whatever the calculated loads are.</summary>
    public bool SameAs(WorkProgram other) => Element == other.Element && From == other.From && To == other.To
        && Steps.Select(s => (s.Switch, s.Close)).SequenceEqual(other.Steps.Select(s => (s.Switch, s.Close)))
        && Dark.Select(s => s.Id).SequenceEqual(other.Dark.Select(s => s.Id));
}

/// <summary>
/// Separates a place of work so that as few customers as possible are without supply. Whoever can be supplied from
/// another side is moved there first, and the place of work loses its own supply last.
/// </summary>
internal static class WorkPlanner
{
    /// <param name="Before">The network as it is without the plan.</param>
    public sealed record Result(SwitchingPlan? Plan, string? Problem, Topology? Before = null, PlanScope? Scope = null, PlanLimits? Limits = null)
    {
        public static Result No(string problem) => new(null, problem);
    }

    /// <param name="closed">Positions from which the switching begins.</param>
    /// <param name="sources">Substations that have supply themselves, null when all have.</param>
    /// <param name="locked">Nodes that another running plan counts on.</param>
    public static Result Plan(GridModel model, GridElement element, WorkPlace place, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes,
        PlanConditions conditions, int[]? sources, bool[]? available, Func<int, bool> locked, int id, DateTime now, int search)
    {
        var (inside, boundary) = (element.Nodes(model), element.Boundary(model));
        if (inside.Any(n => !model.IsBranchNode(n) && model.Buses[n].IsSource)) return Result.No(L($"{element.Name} napaja ceo deo mreže i ne može da se isključi na ovaj način."));
        if (boundary.Count == 0) return Result.No(L($"{element.Name} ne može da se odvoji od mreže."));
        // A ban in the name of another job would not let this one be secured.
        if (boundary.Where(sw => tags[sw] is not null).Cast<int?>().FirstOrDefault() is { } banned) return Result.No(L($"Na {model.Switches[banned].Id} već postoji zabrana: {tags[banned]}"));

        var before = Topology.Trace(model, closed, sources);
        var opened = (bool[])closed.Clone();
        foreach (var sw in boundary) opened[sw] = false;
        var without = Topology.Trace(model, opened, sources);
        int[] core = [.. inside, .. before.Order.Where(n => !without.IsLive(n) && !inside.Contains(n))];
        if (core.Any(faultNodes.Contains)) return Result.No(L("U tom delu mreže postoji kvar. Planirani rad čeka njegovo otklanjanje."));
        if (core.Any(locked)) return Result.No(L("Tim delom mreže sada upravlja drugi plan."));
        if (boundary.All(sw => !closed[sw])) return Result.No(GridEngine.AlreadySeparated);

        var limits = new PlanLimits(model, before, conditions);
        var result = Try(1);
        return result.Plan is { Limited: true } plan && Try(2) is { Plan: { } wide } other && wide.CustomersOutAfter < plan.CustomersOutAfter ? other : result;

        Result Try(int rings)
        {
            var scope = PlanScope.Around(model, before, core, locked, rings);
            if (scope.Substations.Any(before.Loops.Contains)) return Result.No(L("Mreža je tada u petlji ili paralelnom radu, pa plan ne može da se izračuna."));
            var (all, limited, blocked) = RestorationSearch.Run(model, scope, Topology.Trace(model, opened, scope.Substations), opened, tags,
                faultNodes.Union(inside).ToHashSet(), limits, allowManual: true, search);
            // The search also opens the switch that is itself being worked on, but separating it needs only what is around.
            var found = all.Where(f => !(inside.Contains(model.Switches[f.Switch].Bus) && inside.Contains(model.BranchNode(model.Switches[f.Switch].Branch)))).ToList();
            var up = boundary.Where(sw => closed[sw] && before.ParentSwitch[Inside(sw)] == sw).ToList();
            var down = boundary.Where(sw => closed[sw] && !up.Contains(sw)).ToList();
            var steps = Arrange(found, up, down);
            if (!IsSound(scope, steps)) steps = [.. up.Concat(down).Select(sw => Open(sw)), .. found.Select(f => (f.Switch, f.Close, f.Reason))];
            if (!IsSound(scope, steps, limitsToo: false)) return Result.No(L("Mesto rada ne može da se isključi bez petlje ili paralelnog rada. Uporedi sa drugim radovima u istom terminu."));
            var note = limited ? SwitchingPlanner.LimitedNote(model)
                : blocked ? L("Deo potrošača ostaje bez napona jer rezervni pravac koristi drugi plan.") : null;
            var work = After(closed, steps);
            return new(SwitchingPlanner.Finish(model, scope, new SwitchingPlan(id, PlanKind.Isolation, PlanStatus.Proposed, now, Timed(model, steps), 0, 0, 0, 0, note)
                { Limited = limited, Blocked = blocked, Work = place }, Topology.Trace(model, closed, scope.Substations), closed, Topology.Trace(model, work, scope.Substations), limits), null, before, scope, limits);
        }

        int Inside(int sw) => model.Switches[sw].Bus is var bus && inside.Contains(bus) ? bus : model.BranchNode(model.Switches[sw].Branch);

        static (int Switch, bool Close, string Reason) Open(int sw) => (sw, false, L("Odvajanje mesta rada"));

        // Everything behind the place of work moves to its reserve one part after another, each interrupted only for a moment.
        List<(int Switch, bool Close, string Reason)> Arrange(List<(int Switch, bool Close, string Reason)> found, List<int> up, List<int> down)
        {
            var parts = down.ToDictionary(sw => sw, sw => Topology.Flood(model, opened, [model.OtherNode(sw, Inside(sw))]));
            var steps = new List<(int, bool, string)>();
            var waiting = new List<(int Switch, bool Close, string Reason)>();
            var separated = new HashSet<int>();
            foreach (var step in found)
            {
                waiting.Add(step);
                if (!step.Close || PartOf(step.Switch) is not { } part) continue;
                // Load that has to make room first does not depend on this part, so nobody here waits for it.
                steps.AddRange(waiting.Where(w => PartOf(w.Switch) is null).Select(w => (w.Switch, w.Close, w.Reason)));
                if (separated.Add(part)) steps.Add(Open(part));
                steps.AddRange(waiting.Where(w => PartOf(w.Switch) is not null).Select(w => (w.Switch, w.Close, w.Reason)));
                waiting.Clear();
            }
            steps.AddRange(up.Select(sw => Open(sw)));
            steps.AddRange(down.Where(sw => !separated.Contains(sw)).Select(sw => Open(sw)));
            steps.AddRange(waiting.Select(w => (w.Switch, w.Close, w.Reason)));
            return steps;

            int? PartOf(int sw) => parts.Where(p => p.Value.Contains(model.Switches[sw].Bus) || p.Value.Contains(model.BranchNode(model.Switches[sw].Branch)))
                .Select(p => (int?)p.Key).FirstOrDefault();
        }

        // The order has changed, so every state on the way has to be allowed and within the limits too.
        bool IsSound(PlanScope scope, List<(int Switch, bool Close, string Reason)> steps, bool limitsToo = true)
        {
            var work = (bool[])closed.Clone();
            foreach (var (sw, close, _) in steps)
            {
                if (Interlock.Check(model, work, tags, faultNodes, sw, close, available) is not null) return false;
                work[sw] = close;
                if (!close || !limitsToo) continue;
                var topology = Topology.Trace(model, work, scope.Substations);
                var ends = new[] { model.Switches[sw].Bus, model.BranchNode(model.Switches[sw].Branch) }.Where(topology.IsLive).ToArray();
                if (ends.Length == 0) continue;
                var state = limits.After(topology, scope.Substations, ends, protect: true);
                if (!state.Converged || state.Loading > SwitchingPlanner.MaxLoadingPercent || state.Voltage < SwitchingPlanner.MinVoltagePu || state.Unprotected > 0) return false;
            }
            return true;
        }
    }

    private static bool[] After(bool[] closed, IEnumerable<(int Switch, bool Close, string Reason)> steps)
    {
        var work = (bool[])closed.Clone();
        foreach (var (sw, close, _) in steps) work[sw] = close;
        return work;
    }

    /// <summary>A crew that is to give supply back takes its place before the supply is interrupted.</summary>
    internal static PlanStep[] Timed(GridModel model, List<(int Switch, bool Close, string Reason)> steps)
    {
        var result = new PlanStep[steps.Count];
        var inPosition = new HashSet<int>();
        for (var i = 0; i < steps.Count; i++)
        {
            var (sw, close, reason) = steps[i];
            var manual = !model.Switches[sw].Remote;
            var next = close ? [] : Enumerable.Range(i + 1, steps.Count - i - 1).TakeWhile(k => steps[k].Close).Where(k => !model.Switches[steps[k].Switch].Remote).ToList();
            result[i] = new PlanStep(sw, close, reason, inPosition.Contains(i) ? SwitchingPlanner.CrewOnSite
                : manual || next.Count > 0 ? SwitchingPlanner.CrewTravel : SwitchingPlanner.RemoteDelay);
            inPosition.UnionWith(next);
        }
        return result;
    }

    /// <summary>Writes the plan down for people, with everybody it concerns.</summary>
    public static WorkProgram Describe(GridModel model, GridElement element, SwitchingPlan plan, bool[] closed, string?[] tags, PlanConditions conditions,
        int[]? sources, Topology before, DateTime from, DateTime to, DemandOutlook demand)
    {
        var work = (bool[])closed.Clone();
        var since = new Dictionary<int, double>();
        var lost = new SortedDictionary<int, double>();
        var minutes = 0.0;
        var stations = model.Buses.Where(b => !b.IsSource && before.IsLive(b.Index)).Select(b => b.Index).ToList();
        foreach (var step in plan.Steps)
        {
            minutes += step.Delay.TotalMinutes;
            work[step.Switch] = step.Close;
            var topology = Topology.Trace(model, work, sources);
            foreach (var s in stations)
            {
                if (!topology.IsLive(s)) since.TryAdd(s, minutes);
                else if (since.Remove(s, out var start)) lost[s] = lost.GetValueOrDefault(s) + minutes - start;
            }
        }
        var dark = since.Keys.Order().ToList();
        WorkStation Station(int bus, double length) => new(model.Buses[bus].Id, model.Buses[bus].Name, model.Buses[bus].Customers, Math.Round(length, 1));

        var moved = plan.Steps.Select(s => s.Switch).Distinct().Where(sw => work[sw] != model.Switches[sw].NormallyClosed).Order().ToList();
        var final = Topology.Trace(model, work, sources);
        var ends = moved.SelectMany(sw => new[] { model.Switches[sw].Bus, model.BranchNode(model.Switches[sw].Branch) });
        var back = moved.Count == 0 ? null : SwitchingPlanner.ReturnToNormal(model, PlanScope.Around(model, final, ends), moved, work, tags,
            new PlanLimits(model, final, conditions), 0, to);
        var inside = element.Nodes(model).Where(n => !model.IsBranchNode(n)).Order().ToList();
        WorkStep Step(PlanStep s) => new(model.Switches[s.Switch].Id, s.Close, model.Switches[s.Switch].Remote, s.Reason);

        return new(element.Id, from, to, [.. element.Boundary(model).Select(sw => model.Switches[sw].Id)],
            [.. plan.Steps.Select(Step)], [.. (back?.Steps ?? []).Select(Step)],
            [.. dark.Select(s => Station(s, 0))], [.. lost.Where(l => !since.ContainsKey(l.Key)).Select(l => Station(l.Key, l.Value))],
            Math.Round(plan.MaxLoadingAfter, 1), double.IsFinite(plan.MinVoltageAfter) ? Math.Round(plan.MinVoltageAfter, 4) : 1, Math.Round(dark.Sum(Energy), 1), plan.Note)
        {
            Plants = [.. inside.SelectMany(model.PlantsAt).Select(p => new WorkPlant(p.Id, p.Name, p.Kw))],
            RoofKwp = inside.Sum(b => model.Buses[b].PvKwp), Production = plan.Production, Protection = plan.Protection, Demand = plan.Demand,
        };

        double Energy(int bus)
        {
            var (b, kwh) = (model.Buses[bus], 0.0);
            for (var t = from; t < to; t += TimeSpan.FromMinutes(15))
                kwh += demand.Kw(b, t) * Math.Min(0.25, (to - t).TotalHours);
            return kwh;
        }
    }
}
