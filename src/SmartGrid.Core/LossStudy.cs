namespace SmartGrid.Core;

public enum LossGoal
{
    /// <summary>Lower losses in lines and cables.</summary>
    Losses,
    /// <summary>A lower peak of the more loaded of two neighbouring feeders, measured at their heads.</summary>
    Balance,
}

/// <param name="LeastKwh">A change that saves less in the period is not worth it.</param>
/// <param name="MostChanges">After so many changes the search ends.</param>
/// <param name="AllowManual">A normally open switch with remote control may be replaced by one without it.</param>
/// <param name="LeastPercent">With <see cref="LossGoal.Balance"/>: a change that lowers the peak by fewer percentage points is not worth it.</param>
public sealed record LossOptions(double LeastKwh = 50, int MostChanges = 10, bool AllowManual = false, LossGoal Goal = LossGoal.Losses, double LeastPercent = 5);

/// <summary>One open point moves from one switch to another. Each change counts on all the earlier ones.</summary>
/// <param name="Close">Normally open until now.</param>
/// <param name="Open">Normally closed until now.</param>
/// <param name="MovedKw">Highest demand in the period of the stations that get another feeder, each at its own time.</param>
/// <param name="Loading">Highest loading of the feeders and transformers concerned, with the highest demand in the period.</param>
/// <param name="Voltage">Lowest voltage there, in per unit.</param>
/// <param name="WaitingBefore">After a fault at the beginning of one of the two feeders, customers that have to wait for a crew. The worse of the two.</param>
/// <param name="SavedKwh">Negative when the change balances the feeders at the price of more losses.</param>
public sealed record OpenPointChange(int Close, int Open, string From, string To, int Stations, double MovedKw, double SavedKwh,
    double LoadingBefore, double Loading, double VoltageBefore, double Voltage, int WaitingBefore, int Waiting)
{
    /// <summary>Peak at the heads of the two feeders, the more loaded one, in percent of the first section's rating. Null for a change within one feeder.</summary>
    public (double Before, double After)? HeadPeak { get; init; }
}

/// <param name="LossesKwh">In the normal state as it is now. Only lines and cables: the model has no resistance of the transformers.</param>
/// <param name="Refused">How many changes would lower the losses, but something else does not allow them.</param>
/// <param name="Complete">False when the search ended at the largest number of changes.</param>
public sealed record LossStudyResult(DateTime From, int Days, double DemandKwh, double LossesKwh, IReadOnlyList<OpenPointChange> Changes, int Refused, bool Complete, DemandBasis? Demand)
{
    public LossGoal Goal { get; init; }
    public double SavedKwh => Changes.Sum(c => c.SavedKwh);
}

/// <summary>
/// Looks for normally open points with lower losses, one branch exchange after another: an open switch is closed and another one
/// in the same loop is opened, so the network stays radial. Every exchange has to keep the limits of a normal state, the
/// protection, the room for solar plants and the reserves that the network has now.
/// </summary>
public static class LossStudy
{
    public const int Days = 7;
    /// <summary>The most that one study may propose.</summary>
    public const int MostChanges = 50;
    /// <summary>The server has the network to watch at the same time.</summary>
    private static readonly ParallelOptions Half = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
    /// <summary>Stricter than for a plan, which lasts only until a repair ends. What is worse already now must not get any worse.</summary>
    public const double MaxLoadingPercent = 80, MinVoltagePu = 0.95;

    /// <summary>
    /// Reserves are compared for faults at these hours of the day with the highest demand. With the highest demand alone, a reserve
    /// that is too small for it anyway could get worse at all other times without being noticed.
    /// </summary>
    private static readonly int[] ReserveHours = [0, 4, 8, 12, 16, 20];

    /// <param name="Score">Kilowatt hours saved, or percentage points of peak loading.</param>
    private sealed record Exchange(int Close, int Open, double Score, int MovedNode, int[] Feeders, (double Before, double After)? HeadPeak = null);

    /// <param name="conditions">Everything except the demand.</param>
    internal static LossStudyResult Run(GridModel model, PlanConditions conditions, DemandOutlook demand, DateTime from, LossOptions options)
    {
        var times = Enumerable.Range(0, Days * 24).Select(h => from.AddHours(h)).ToArray();
        var series = demand.Series(times);
        var factor = model.Buses.Select(b => Math.Tan(Math.Acos(b.PowerFactor))).ToArray();
        conditions = conditions with { Loads = demand.Peak(from, TimeSpan.FromDays(Days)) };
        var loads = Enumerable.Range(0, times.Length).Select(h => new BusLoads([.. series.Select(s => s[h])], [.. series.Select((s, b) => s[h] * factor[b])])).ToArray();

        var busiest = from.AddDays(Enumerable.Range(0, Days).MaxBy(d => Enumerable.Range(d * 24, 24).Max(h => series.Sum(s => s[h]))));
        var afterFault = ReserveHours.Select(h => conditions with { Loads = demand.Peak(busiest.AddHours(h), GridEngine.RestorationHorizon) }).ToArray();

        var closed = model.NormalState();
        var changes = new List<OpenPointChange>();
        var refused = new HashSet<(int, int)>();
        var everRefused = new HashSet<(int, int)>();
        var known = new Dictionary<int, Exchange?>();
        // For the network as it is after the changes so far: customers without supply after a fault at the head of a feeder, and losses of a substation.
        var darkAfterFault = new Dictionary<int, (int Remote, int Crew)[]>();
        var losses = new Dictionary<int, double>();
        var total = new double[times.Length];
        var topology = Topology.Trace(model, closed);
        Parallel.For(0, times.Length, Half, h => total[h] = VoltageRegulator.SolveSettled(model, topology, loads[h], conditions.Taps, conditions.ManualTaps, allowLoops: true, targets: conditions.Targets).LossesKw);
        var basis = demand.Basis(model.Feeders.Select(f => f.Index));
        LossStudyResult Result(bool complete) => new(from, Days, series.Sum(s => s.Sum()), total.Sum(), changes, everRefused.Count(r => !changes.Any(c => (c.Close, c.Open) == r)), complete, basis)
            { Goal = options.Goal };
        var balance = options.Goal == LossGoal.Balance;
        var least = balance ? options.LeastPercent : options.LeastKwh;
        // What one percent of loading at the head of a feeder is in kVA.
        var rating = model.Feeders.Select(f => model.Branches[model.Switches[f.HeadSwitch].Branch] is var b && b.Cable.AmpacityA > 0
            ? Math.Sqrt(3) * model.Kv(b.From) * b.Cable.AmpacityA / 100 : double.NaN).ToArray();

        var ties = new HashSet<int>(model.Switches.Where(s => !closed[s.Index] && CanMove(s)).Select(s => s.Index));
        while (true)
        {
            var flows = Flows(model, topology, series, times.Length);
            var open = ties.Where(t => !known.ContainsKey(t)).ToArray();
            var answers = new Exchange?[open.Length];
            Parallel.For(0, open.Length, Half, i => answers[i] = Best(open[i]));
            for (var i = 0; i < open.Length; i++) known[open[i]] = answers[i];

            if (known.Values.OfType<Exchange>().Where(e => e.Score >= least).OrderByDescending(e => e.Score).ThenBy(e => e.Close).FirstOrDefault() is not { } best)
                return Result(true);
            if (changes.Count >= options.MostChanges) return Result(false);

            if (Accept(best) is not { } change)
            {
                refused.Add((best.Close, best.Open));
                everRefused.Add((best.Close, best.Open));
                known.Remove(best.Close); // the next best opening of the same loop
                continue;
            }
            changes.Add(change);
            (closed[best.Close], closed[best.Open]) = (true, false);
            topology = Topology.Trace(model, closed);
            ties.Remove(best.Close);
            ties.Add(best.Open);
            // Only loops that touch these feeders see anything new.
            known.Remove(best.Close);
            var near = best.Feeders.ToHashSet();
            foreach (var tie in known.Keys.Where(t => Ends(t).Any(n => near.Contains(topology.NodeFeeder[n])) || known[t]?.Feeders.Any(near.Contains) == true).ToList()) known.Remove(tie);
            refused.RemoveWhere(r => Ends(r.Item1).Any(n => near.Contains(topology.NodeFeeder[n])));

            Exchange? Best(int tie)
            {
                var (a, b) = (Ends(tie)[0], Ends(tie)[1]);
                if (!topology.IsLive(a) || !topology.IsLive(b) || topology.NodeFeeder[a] < 0 && topology.NodeFeeder[b] < 0) return null;
                if (topology.Loops.Contains(topology.NodeSubstation[a]) || topology.Loops.Contains(topology.NodeSubstation[b])) return null;
                var (up, other) = (PathUp(a), PathUp(b));
                var shared = up.Select(p => p.Node).ToHashSet();
                shared.IntersectWith(other.Select(p => p.Node));
                up = [.. up.TakeWhile(p => !shared.Contains(p.Node))];
                other = [.. other.TakeWhile(p => !shared.Contains(p.Node))];
                var (first, second) = (Side(up), Side(other));
                var around = first.Ohm + second.Ohm;
                if (around <= 0) return null;
                var kv = model.Kv(Bus(tie));
                var feeders = new[] { topology.NodeFeeder[a], topology.NodeFeeder[b] }.Where(f => f >= 0).Distinct().ToArray();
                if (balance) return Balance(tie, a, b, up, other);
                Exchange? found = null;
                // Load D that leaves one side changes the losses by D² times the resistance of the loop, plus 2 D times the difference of what both sides carry.
                foreach (var (path, own, opposite) in new[] { (up, first, second), (other, second, first) })
                    foreach (var (node, sw) in path)
                    {
                        var s = model.Switches[sw];
                        if (!CanMove(s) || refused.Contains((tie, sw)) || !options.AllowManual && model.Switches[tie].Remote && !s.Remote) continue;
                        if (flows.Kw[node] is not { } p) continue; // nothing behind it
                        var q = flows.Kvar[node]!;
                        double sum = 0;
                        for (var h = 0; h < p.Length; h++)
                            sum += (p[h] * p[h] + q[h] * q[h]) * around + 2 * p[h] * (opposite.P[h] - own.P[h]) + 2 * q[h] * (opposite.Q[h] - own.Q[h]);
                        var saved = -sum / (kv * kv) / 1000;
                        if (saved <= 0) continue;
                        var better = found is null || saved > found.Score + 0.01
                            || saved > found.Score - 0.01 && s.Remote && !model.Switches[found.Open].Remote;
                        if (better) found = new(tie, sw, saved, node, feeders);
                    }
                return found;
            }

            // The same loop for the loading of the two feeders: load that moves leaves the head of one and comes to the head of the other.
            Exchange? Balance(int tie, int a, int b, List<(int Node, int Switch)> up, List<(int Node, int Switch)> other)
            {
                var (fa, fb) = (topology.NodeFeeder[a], topology.NodeFeeder[b]);
                if (fa < 0 || fb < 0 || fa == fb || double.IsNaN(rating[fa]) || double.IsNaN(rating[fb])) return null;
                var (ha, hb) = (Head(fa), Head(fb));
                if (flows.Kw[ha] is not { } pa || flows.Kw[hb] is not { } pb) return null;
                var (qa, qb) = (flows.Kvar[ha]!, flows.Kvar[hb]!);
                double Peak(double[] p, double[] q, double[]? dp, double[]? dq, int sign, double r)
                {
                    var most = 0.0;
                    for (var h = 0; h < p.Length; h++)
                    {
                        var (x, y) = (p[h] + sign * (dp?[h] ?? 0), q[h] + sign * (dq?[h] ?? 0));
                        most = Math.Max(most, Math.Sqrt(x * x + y * y) / r);
                    }
                    return most;
                }
                var before = Math.Max(Peak(pa, qa, null, null, 0, rating[fa]), Peak(pb, qb, null, null, 0, rating[fb]));
                Exchange? found = null;
                foreach (var (path, from, to) in new[] { (up, fa, fb), (other, fb, fa) })
                    foreach (var (node, sw) in path)
                    {
                        var s = model.Switches[sw];
                        if (!CanMove(s) || refused.Contains((tie, sw)) || !options.AllowManual && model.Switches[tie].Remote && !s.Remote) continue;
                        if (flows.Kw[node] is not { } p) continue;
                        var q = flows.Kvar[node]!;
                        var (hf, ht) = (from == fa ? (pa, qa) : (pb, qb), to == fa ? (pa, qa) : (pb, qb));
                        var after = Math.Max(Peak(hf.Item1, hf.Item2, p, q, -1, rating[from]), Peak(ht.Item1, ht.Item2, p, q, 1, rating[to]));
                        var gain = before - after;
                        if (gain <= 0) continue;
                        var better = found is null || gain > found.Score + 0.01 || gain > found.Score - 0.01 && s.Remote && !model.Switches[found.Open].Remote;
                        if (better) found = new(tie, sw, gain, node, [fa, fb], (before, after));
                    }
                return found;
            }

            int Head(int feeder) => model.BranchNode(model.Switches[model.Feeders[feeder].HeadSwitch].Branch);

            // Every node from here up to the substation, with the switch above it.
            List<(int Node, int Switch)> PathUp(int node)
            {
                var path = new List<(int, int)>();
                for (; topology.ParentSwitch[node] is >= 0 and var sw; node = model.OtherNode(sw, node)) path.Add((node, sw));
                return path;
            }

            // Resistance of the cables on one side of the loop, and the flow through each of them times its resistance.
            (double Ohm, double[] P, double[] Q) Side(List<(int Node, int Switch)> path)
            {
                var (ohm, kw, kvar) = (0.0, new double[times.Length], new double[times.Length]);
                foreach (var (node, _) in path)
                {
                    if (!model.IsBranchNode(node)) continue;
                    var cable = model.Branches[model.BranchOfNode(node)];
                    var r = cable.Cable.ROhmPerKm * cable.LengthKm;
                    ohm += r;
                    if (flows.Kw[node] is not { } p) continue;
                    var q = flows.Kvar[node]!;
                    for (var h = 0; h < kw.Length; h++) (kw[h], kvar[h]) = (kw[h] + r * p[h], kvar[h] + r * q[h]);
                }
                return (ohm, kw, kvar);
            }
        }

        bool CanMove(Switch s) => s.IsOperable && !model.Branches[s.Branch].Coupler && model.FeederOfHead(s.Index) < 0
            && model.Kv(model.Branches[s.Branch].From) == model.Kv(model.Branches[s.Branch].To);

        int[] Ends(int sw) => [model.Switches[sw].Bus, model.BranchNode(model.Switches[sw].Branch)];
        int Bus(int sw) => model.Switches[sw].Bus;

        // The estimate has found a candidate. Here it is calculated as it would really be.
        OpenPointChange? Accept(Exchange x)
        {
            var next = (bool[])closed.Clone();
            (next[x.Close], next[x.Open]) = (true, false);
            var after = Topology.Trace(model, next);
            if (after.Loops.Count > topology.Loops.Count || after.CustomersOut(model) > topology.CustomersOut(model)) return null;
            int[] ends = [.. Ends(x.Close), .. Ends(x.Open)];
            int[] substations = [.. ends.SelectMany(n => new[] { topology.NodeSubstation[n], after.NodeSubstation[n] }).Where(s => s >= 0).Distinct()];
            var limits = new PlanLimits(model, topology, conditions);
            var old = limits.After(topology, substations, [.. ends.Where(topology.IsLive)], protect: true);
            var now = limits.After(after, substations, [.. ends.Where(after.IsLive)], protect: true);
            if (!now.Converged || now.Loading > Math.Max(MaxLoadingPercent, old.Loading) || now.Voltage < Math.Min(MinVoltagePu, old.Voltage) || now.Unprotected > old.Unprotected) return null;

            foreach (var s in substations) if (!losses.ContainsKey(s)) losses[s] = Losses(topology, s);
            var lossesAfter = substations.ToDictionary(s => s, s => Losses(after, s));
            var kwh = substations.Sum(s => losses[s] - lossesAfter[s]);
            if (!balance && kwh < options.LeastKwh) return null;

            // The normal state stays for years, so also for the sunniest day.
            var sunny = new ProductionInput(PlantStudy.Midsummer.AddHours(8), TimeSpan.FromHours(8), [.. model.Plants.Select(_ => 100.0)], new DemandOutlook(model, from, null, null, []));
            if (PlantStudy.Check(model, topology, after, substations, [.. ends.Where(after.IsLive)], conditions, sunny) is { Fits: false }) return null;

            // A fault at the beginning of either feeder must not leave more customers without supply than it would today.
            var unknown = x.Feeders.Where(f => !darkAfterFault.ContainsKey(f)).ToArray();
            var dark = Enumerable.Range(0, x.Feeders.Length + unknown.Length).Select(_ => new (int Remote, int Crew)[afterFault.Length]).ToArray();
            Parallel.For(0, dark.Length * afterFault.Length, Half, k =>
            {
                var (i, hour) = (k / afterFault.Length, k % afterFault.Length);
                dark[i][hour] = i < x.Feeders.Length ? DarkAfterFault(next, after, x.Feeders[i], afterFault[hour])
                    : DarkAfterFault(closed, topology, unknown[i - x.Feeders.Length], afterFault[hour]);
            });
            for (var i = 0; i < unknown.Length; i++) darkAfterFault[unknown[i]] = dark[x.Feeders.Length + i];
            if (x.Feeders.Where((f, i) => dark[i].Zip(darkAfterFault[f]).Any(p => p.First.Crew > p.Second.Crew || !options.AllowManual && p.First.Remote > p.Second.Remote)).Any()) return null;
            var (waitingBefore, waiting) = (x.Feeders.Max(f => darkAfterFault[f].Max(d => d.Remote)), x.Feeders.Select((_, i) => dark[i].Max(d => d.Remote)).Max());
            // What is known about the others counted on reserves that have just changed.
            darkAfterFault.Clear();
            for (var i = 0; i < x.Feeders.Length; i++) darkAfterFault[x.Feeders[i]] = dark[i];
            foreach (var s in substations) losses[s] = lossesAfter[s];

            var moved = topology.Order.Where(n => !model.IsBranchNode(n) && after.NodeFeeder[n] != topology.NodeFeeder[n]).ToList();
            string Feeder(Topology t) => moved.Select(n => t.NodeFeeder[n]).Where(f => f >= 0).Select(f => (int?)f).FirstOrDefault() is { } f ? model.Feeders[f].Id : model.Feeders[x.Feeders[0]].Id;
            return new(x.Close, x.Open, Feeder(topology), Feeder(after), moved.Count, moved.Sum(b => conditions.Loads.Kw[b]), kwh, old.Loading, now.Loading, old.Voltage, now.Voltage, waitingBefore, waiting)
                { HeadPeak = x.HeadPeak };
        }

        double Losses(Topology t, int substation)
        {
            var kw = new double[times.Length];
            Parallel.For(0, times.Length, Half, h => kw[h] = VoltageRegulator.SolveSettled(model, t, loads[h], conditions.Taps, conditions.ManualTaps, substation, targets: conditions.Targets).LossesKw);
            return kw.Sum();
        }

        // The same two steps as in the engine: what can be done by remote control, and then with crews from the state that this has left.
        (int Remote, int Crew) DarkAfterFault(bool[] state, Topology t, int feeder, PlanConditions expected)
        {
            var head = model.Feeders[feeder].HeadSwitch;
            var first = model.BranchNode(model.Switches[head].Branch);
            if (!t.IsLive(first)) return default;
            var tripped = (bool[])state.Clone();
            tripped[head] = false;
            var (faulty, bans) = (model.SolidSection(first), new string?[model.Switches.Count]);
            return (Restore(allowManual: false), Restore(allowManual: true));

            int Restore(bool allowManual)
            {
                var left = Topology.Trace(model, tripped);
                int[] core = [.. t.Order.Where(n => !left.IsLive(n))];
                if (core.Length == 0) return 0;
                var plan = SwitchingPlanner.Restore(model, PlanScope.Around(model, left, core), tripped, bans, faulty, new PlanLimits(model, left, expected),
                    allowManual, 0, from, SwitchingPlanner.QuickSearch);
                foreach (var step in plan.Steps) tripped[step.Switch] = step.Close;
                return plan.CustomersOutAfter;
            }
        }
    }

    /// <summary>Demand behind every node, hour by hour. Null where there is none. Losses are left out, which is good enough for a comparison.</summary>
    private static (double[]?[] Kw, double[]?[] Kvar) Flows(GridModel model, Topology topology, double[][] series, int hours)
    {
        var (kw, kvar) = (new double[]?[model.NodeCount], new double[]?[model.NodeCount]);
        for (var i = topology.Order.Count - 1; i >= 0; i--)
        {
            var node = topology.Order[i];
            if (!model.IsBranchNode(node) && model.Buses[node] is { PeakKw: > 0 } bus)
            {
                var factor = Math.Tan(Math.Acos(bus.PowerFactor));
                var (p, q) = (kw[node] ??= new double[hours], kvar[node] ??= new double[hours]);
                for (var h = 0; h < hours; h++) (p[h], q[h]) = (p[h] + series[node][h], q[h] + series[node][h] * factor);
            }
            // The busbar of a substation is the root, and what comes together there is not needed.
            if (kw[node] is not { } own || topology.ParentSwitch[node] is not (>= 0 and var sw) || model.OtherNode(sw, node) is var parent && topology.ParentSwitch[parent] < 0) continue;
            var (toKw, toKvar) = (kw[parent] ??= new double[hours], kvar[parent] ??= new double[hours]);
            for (var h = 0; h < hours; h++) (toKw[h], toKvar[h]) = (toKw[h] + own[h], toKvar[h] + kvar[node]![h]);
        }
        return (kw, kvar);
    }

    /// <summary>The same network with other normally open points. It is used only after somebody has imported and approved it.</summary>
    public static GridModel Apply(GridModel model, IEnumerable<OpenPointChange> changes) => Apply(model, changes.Select(c => (c.Close, c.Open)));

    /// <summary>For changes that come from outside.</summary>
    /// <returns>Null when they do not fit this network: an unknown switch, a loop, somebody without supply, or nothing that is different.</returns>
    public static GridModel? Apply(GridModel model, IReadOnlyList<string> close, IReadOnlyList<string> open)
    {
        if (close.Count == 0 || close.Count != open.Count || close.Count > MostChanges) return null;
        var wanted = close.Concat(open).ToHashSet();
        var switches = model.Switches.Where(s => wanted.Contains(s.Id)).ToLookup(s => s.Id);
        if (wanted.Any(id => switches[id].Count() != 1 || !switches[id].First().IsOperable)) return null;
        var changed = Apply(model, close.Zip(open).Select(p => (switches[p.First].First().Index, switches[p.Second].First().Index)));
        var (before, after) = (Topology.Trace(model, model.NormalState()), Topology.Trace(model, changed.NormalState()));
        return changed.NormalPositions.SequenceEqual(model.NormalPositions) || after.Loops.Count > before.Loops.Count || after.CustomersOut(model) > before.CustomersOut(model) ? null : changed;
    }

    private static GridModel Apply(GridModel model, IEnumerable<(int Close, int Open)> changes)
    {
        var closed = model.NormalState();
        foreach (var c in changes) (closed[c.Close], closed[c.Open]) = (true, false);
        return model.WithSwitches([.. model.Switches.Select(s => s with { NormallyClosed = closed[s.Index] })]);
    }
}
