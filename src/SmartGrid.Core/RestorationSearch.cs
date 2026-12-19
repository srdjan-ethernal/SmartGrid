namespace SmartGrid.Core;

/// <summary>
/// Finds the switching that gives supply back to as many customers as the limits allow. A reserve that is full is
/// relieved first: its load moves to other feeders, one live section after another, and those are relieved the same way.
/// </summary>
internal sealed class RestorationSearch
{
    /// <summary>Moves of live load that one closing may need. Every move interrupts somebody for a moment.</summary>
    private const int MaxMoves = 3;
    /// <summary>How many of the best moves that help only partly are followed further.</summary>
    private const int Width = 4;
    private const int PartsTried = 6, TiesTried = 3;
    private const double Progress = 1e-4;

    private readonly GridModel _model;
    private readonly SupplyChecker _checker;
    private readonly int _most;
    private readonly string?[] _tags;
    private readonly bool _allowManual;
    private readonly bool[] _locked;
    private readonly int[] _core;
    private readonly HashSet<int> _zone;
    private readonly bool[] _work;
    private readonly List<(int Switch, bool Close, string Reason)> _steps = [];
    /// <summary>Switches that live load may be moved with.</summary>
    private readonly Switch[] _movable;
    private bool _undone;
    private readonly Dictionary<(string State, int Open, int Most), List<Move>?> _answers = [];

    /// <summary>Open one switch, unless it is -1, then close another one.</summary>
    /// <param name="Customers">Those that lose supply in between.</param>
    /// <param name="Node">Where the limits are checked when nothing is closed: the load has to leave, whatever else happens.</param>
    private readonly record struct Move(int Open, int Close, int Customers, int Node = -1);

    /// <param name="most">Calculations after which no further moves are looked for.</param>
    private RestorationSearch(NetworkPart part, SupplyChecker checker, int most, int[] core, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, Func<int, bool> locked, bool allowManual, bool moveManually = false)
    {
        (_model, _checker, _most, _allowManual) = (part.Model, checker, most, allowManual);
        _tags = [.. part.Switches.Select(s => tags[s])];
        _work = [.. part.Switches.Select(s => closed[s])];
        _locked = [.. part.Nodes.Select(locked)];
        // Only by remote control, so that those customers notice nothing but a momentary interruption.
        _movable = [.. _model.Switches.Where(s => (s.Remote || moveManually) && s.IsOperable && _tags[s.Index] is null && SameVoltage(s)
            && !_locked[s.Bus] && !_locked[_model.BranchNode(s.Branch)])];
        _core = [.. core.Select(part.NodeOf)];
        _zone = Topology.Flood(_model, _work, core.Where(faultNodes.Contains).Select(part.NodeOf), sw => !Usable(sw));
    }

    /// <returns>Steps in terms of the whole network, and what stays without supply for which reason.</returns>
    public static (List<(int Switch, bool Close, string Reason)> Steps, bool Limited, bool Blocked) Run(GridModel model, PlanScope scope, Topology before,
        bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, PlanLimits limits, bool allowManual, int most)
    {
        var part = new NetworkPart(model, Topology.Flood(model, closed, scope.Core).Union(before.Order), scope.Substations);
        var checker = new SupplyChecker(part, limits, [.. part.Switches.Select(s => closed[s])]);
        RestorationSearch New() => new(part, checker, most, scope.Core, closed, tags, faultNodes, scope.Locked, allowManual);

        var best = New();
        best.Restore(Order.SplitFirst);
        // What was connected first may have taken the room that the rest needed.
        foreach (var order in new[] { Order.MovesFirst, Order.LargestFirst })
        {
            if (!best.Reachable(locked: false) || checker.Effort > most) break;
            var other = New();
            other.Restore(order);
            if ((other.Dark(), other._steps.Count).CompareTo((best.Dark(), best._steps.Count)) < 0) best = other;
        }
        return ([.. best._steps.Select(s => (part.Switches[s.Switch], s.Close, s.Reason))], best.Reachable(locked: false), best.Reachable(locked: true));
    }

    /// <summary>The fewest moves that bring the feeder or the substation at the core of the scope within the limits.</summary>
    /// <returns>Steps in terms of the whole network, null when there are none.</returns>
    public static List<(int Switch, bool Close, string Reason)>? Relieve(GridModel model, PlanScope scope, Topology before,
        bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, PlanLimits limits, bool manual, int most)
    {
        var part = new NetworkPart(model, Topology.Flood(model, closed, scope.Core).Union(before.Order), scope.Substations);
        var checker = new SupplyChecker(part, limits, [.. part.Switches.Select(s => closed[s])]);
        var search = new RestorationSearch(part, checker, most, scope.Core, closed, tags, faultNodes, scope.Locked, manual, manual);
        if (search.Relieve([new Move(-1, -1, 0, part.NodeOf(scope.Core[0]))], MaxMoves) is not { } found) return null;
        return [.. found.Moves.SelectMany(m => new[] { (part.Switches[m.Open], false, L("Rasterećenje")), (part.Switches[m.Close], true, L("Napajanje sa susednog izvoda")) })];
    }

    private bool Usable(int sw) => _model.Switches[sw].IsOperable && _tags[sw] is null && (_allowManual || _model.Switches[sw].Remote);

    private void Add(int sw, bool close, string reason)
    {
        _work[sw] = close;
        _answers.Clear();
        // Closed a moment ago and not needed after all: what it supplied is then still without supply, not moved.
        if (!close && _steps is [.., { Close: true } last] && last.Switch == sw) { _steps.RemoveAt(_steps.Count - 1); _undone = true; return; }
        _steps.Add((sw, close, close && _undone ? L("Napajanje po rezervnom pravcu") : reason));
        _undone = false;
    }

    private enum Order
    {
        /// <summary>Splits the island before anybody who has supply is touched.</summary>
        SplitFirst,
        /// <summary>Makes room for the whole island before it is split.</summary>
        MovesFirst,
        /// <summary>Makes room also for parts of the island, as long as they are larger than those that fit without it.</summary>
        LargestFirst,
    }

    private void Restore(Order order)
    {
        foreach (var sw in _zone.SelectMany(_model.SwitchesAt).Distinct().Order())
            if (_work[sw] && Usable(sw)) Add(sw, false, L("Izolacija kvara"));
        while (DeadIslands() is { Count: > 0 } islands)
        {
            if (islands.Any(Directly)) continue;
            bool Split() => islands.Any(i => InParts(i, 0));
            bool Whole() => islands.Any(WithRelief);
            bool Parts() => islands.Any(i => InParts(i, MaxMoves));
            if (!(order switch { Order.SplitFirst => Split() || Whole() || Parts(), Order.MovesFirst => Whole() || Split() || Parts(), _ => Whole() || Parts() || Split() })) break;
        }
    }

    // ---- what can be done with one island ----------------------------------------------------------

    private bool Directly(HashSet<int> island)
    {
        if (BestTie(_work, island) is not { } tie) return false;
        Add(tie.Switch, true, _model.Switches[tie.Switch].NormallyClosed ? L("Napajanje po osnovnom pravcu") : L("Napajanje po rezervnom pravcu"));
        return true;
    }

    private bool WithRelief(HashSet<int> island)
    {
        var ties = LiveTies(_work, Trace(_work), island).Select(t => new Move(-1, t.Switch.Index, 0)).ToList();
        return Relieve(ties, MaxMoves) is { } found && Carry(found.Moves, found.Goal);
    }

    /// <summary>The whole island does not fit on any single tie: split it and serve the largest part that does.</summary>
    private bool InParts(HashSet<int> island, int moves)
    {
        var parts = new List<(int Split, HashSet<int> Nodes, int Customers)>();
        foreach (var s in island.SelectMany(_model.SwitchesAt).Distinct().Order().Select(i => _model.Switches[i]))
        {
            if (!_work[s.Index] || !Usable(s.Index) || !island.Contains(s.Bus)) continue;
            var trial = With(_work, new Move(s.Index, -1, 0));
            foreach (var seed in new[] { s.Bus, _model.BranchNode(s.Branch) })
            {
                var part = Topology.Flood(_model, trial, [seed]);
                if (Customers(part) is > 0 and var customers && LiveTies(trial, Trace(trial), part).Any()) parts.Add((s.Index, part, customers));
            }
        }

        if (moves > 0)
        {
            foreach (var part in parts.OrderByDescending(p => p.Customers).Take(PartsTried))
            {
                var trial = With(_work, new Move(part.Split, -1, 0));
                var ties = LiveTies(trial, Trace(trial), part.Nodes).Select(t => new Move(part.Split, t.Switch.Index, 0)).ToList();
                if (Relieve(ties, moves) is { } found) return Carry(found.Moves, found.Goal);
            }
            return false;
        }

        (int Split, int Tie, double Loading, int Customers)? best = null;
        foreach (var part in parts.OrderByDescending(p => p.Customers))
        {
            if (best is not null && part.Customers < best.Value.Customers) break;
            if (BestTie(With(_work, new Move(part.Split, -1, 0)), part.Nodes) is { } tie && (best is null || tie.Loading < best.Value.Loading))
                best = (part.Split, tie.Switch, tie.Loading, part.Customers);
        }
        return best is { } b && Carry([], new Move(b.Split, b.Tie, 0));
    }

    private bool Carry(IReadOnlyList<Move> moves, Move goal)
    {
        foreach (var m in moves)
        {
            Add(m.Open, false, L("Prebacivanje opterećenja na susedni izvod"));
            Add(m.Close, true, L("Prebacivanje opterećenja na susedni izvod"));
        }
        if (goal.Open >= 0) Add(goal.Open, false, L("Podela ostrva zbog ograničenja rezerve"));
        Add(goal.Close, true, _model.Switches[goal.Close].NormallyClosed ? L("Napajanje po osnovnom pravcu") : L("Napajanje po rezervnom pravcu"));
        return true;
    }

    private (int Switch, double Loading)? BestTie(bool[] state, HashSet<int> island)
    {
        (int Switch, double Loading, bool Preferred)? best = null;
        foreach (var (s, node) in LiveTies(state, Trace(state), island).OrderBy(t => t.Switch.Index))
        {
            if (At(With(state, new Move(-1, s.Index, 0)), node) is not { Ok: true } check) continue;
            if (best is null || (s.NormallyClosed && !best.Value.Preferred) || (s.NormallyClosed == best.Value.Preferred && check.Loading < best.Value.Loading))
                best = (s.Index, check.Loading, s.NormallyClosed);
        }
        return best is { } b ? (b.Switch, b.Loading) : null;
    }

    // ---- making room -------------------------------------------------------------------------------

    /// <summary>The fewest moves after which one of the goals is within the limits.</summary>
    private (List<Move> Moves, Move Goal)? Relieve(List<Move> goals, int most)
    {
        var tried = goals.Select(g => (Goal: g, Check: At(With(_work, g), NodeOf(g))))
            .OrderBy(g => g.Check.Violation).ThenBy(g => g.Goal.Close).Take(TiesTried).ToList();
        for (var count = 1; count <= most; count++)
        {
            (List<Move> Moves, Move Goal, double Loading)? best = null;
            foreach (var (goal, check) in tried)
            {
                if (MakeRoom(_work, goal, check, count) is not { } found) continue;
                var loading = At(With(Apply(_work, found), goal), NodeOf(goal)).Loading;
                if (best is null || Better(found, loading, best.Value.Moves, best.Value.Loading)) best = (found, goal, loading);
            }
            if (best is { } b) return (b.Moves, b.Goal);
            if (_checker.Effort > _most) return null;
        }
        return null;
    }

    private int NodeOf(Move goal) => goal.Close >= 0 ? _model.Switches[goal.Close].Bus : goal.Node;

    private static bool Better(List<Move> moves, double loading, List<Move> than, double thanLoading)
    {
        var (a, b) = (moves.Sum(m => m.Customers), than.Sum(m => m.Customers));
        return moves.Count != than.Count ? moves.Count < than.Count : a != b ? a < b : loading < thanLoading;
    }

    /// <summary>Moves that have to come before <paramref name="goal"/>, at most <paramref name="most"/>, or null.</summary>
    /// <param name="check">The goal tried without them.</param>
    private List<Move>? MakeRoom(bool[] state, Move goal, SupplyCheck check, int most)
    {
        if (check.Ok) return [];
        if (most == 0 || _checker.Effort > _most) return null;
        // The same moves in another order lead to the same question.
        var key = (_checker.Key(state, goal.Close >= 0 ? goal.Close : -2 - goal.Node), goal.Open, most);
        if (!_answers.TryGetValue(key, out var answer)) _answers[key] = answer = LookForRoom(state, goal, check, most);
        return answer is null ? null : [.. answer];
    }

    private List<Move>? LookForRoom(bool[] state, Move goal, SupplyCheck check, int most)
    {
        var node = NodeOf(goal);
        var helpful = new List<(Move Move, SupplyCheck After)>();
        foreach (var (open, ties, customers) in Movables(state, goal, check))
        {
            // What is left of the problem depends on what goes away, not on where it goes, unless the reserve itself goes.
            var without = At(With(With(state, new Move(open, -1, 0)), goal), node);
            foreach (var tie in ties)
            {
                var move = new Move(open, tie, customers);
                var after = without.Substation >= 0 ? without : At(With(With(state, move), goal), node);
                if (after.Violation < check.Violation - Progress && (most > 1 || after.Ok)) helpful.Add((move, after));
            }
        }

        List<Move>? best = null;
        var partly = 0;
        foreach (var (move, after) in helpful.OrderBy(h => h.After.Violation > 0 ? 1 : 0).ThenBy(h => h.After.Ok ? h.Move.Customers : h.After.Violation).ThenBy(h => h.Move.Open).ThenBy(h => h.Move.Close))
        {
            if (!after.Ok && ++partly > Width) break;
            if (best is not null && best.Count == 1 && move.Customers > best[0].Customers) break;
            // The neighbour that takes the load over may have to get rid of some of its own first.
            if (MakeRoom(state, move, At(With(state, move), _model.Switches[move.Close].Bus), most - 1) is not { } first) continue;
            List<Move> moves = [.. first, move];
            var next = Apply(state, moves);
            if (MakeRoom(next, goal, At(With(next, goal), node), most - moves.Count) is not { } rest) continue;
            moves.AddRange(rest);
            if (best is null || Better(moves, 0, best, 0)) best = moves;
        }
        return best;
    }

    /// <summary>Live sections that can leave the feeder or substation where the limit is, and the open points they can go to.</summary>
    private IEnumerable<(int Open, List<int> Ties, int Customers)> Movables(bool[] state, Move goal, SupplyCheck check)
    {
        var topology = Trace(state);
        // A switch already used on the way here would only take the load back.
        bool Free(Switch s) => state[s.Index] == _work[s.Index];
        var ties = _movable.Where(s => !state[s.Index] && s.Index != goal.Close && Free(s)
            && topology.IsLive(s.Bus) && topology.IsLive(_model.BranchNode(s.Branch))).ToList();
        foreach (var s in _movable)
        {
            if (!state[s.Index] || s.Index == goal.Open || !Free(s) || !topology.IsLive(s.Bus) || topology.NodeSubstation[s.Bus] != check.Substation) continue;
            var down = topology.ParentSwitch[s.Bus] == s.Index ? s.Bus : _model.BranchNode(s.Branch);
            if (!check.WholeSubstation && topology.NodeFeeder[down] != check.Feeder) continue;
            var part = Topology.Flood(_model, With(state, new Move(s.Index, -1, 0)), [down]);
            if (!part.Any(n => !_model.IsBranchNode(n) && _checker.HasLoad(n))) continue;
            var to = new List<int>();
            foreach (var t in ties)
            {
                var (bus, cable) = (part.Contains(t.Bus), part.Contains(_model.BranchNode(t.Branch)));
                if (bus == cable) continue;
                var other = bus ? _model.BranchNode(t.Branch) : t.Bus;
                if (check.WholeSubstation ? topology.NodeSubstation[other] != check.Substation : topology.NodeFeeder[other] != check.Feeder) to.Add(t.Index);
            }
            if (to.Count > 0) yield return (s.Index, to, Customers(part));
        }
    }

    private static bool[] With(bool[] state, Move move)
    {
        var result = (bool[])state.Clone();
        if (move.Open >= 0) result[move.Open] = false;
        if (move.Close >= 0) result[move.Close] = true;
        return result;
    }

    private static bool[] Apply(bool[] state, IEnumerable<Move> moves) => moves.Aggregate(state, With);

    private Topology Trace(bool[] state) => Topology.Trace(_model, state);

    private SupplyCheck At(bool[] state, int node) => _checker.At(state, node);

    // ---- what has no supply ------------------------------------------------------------------------

    private int Customers(HashSet<int> nodes) => nodes.Where(n => !_model.IsBranchNode(n)).Sum(n => _model.Buses[n].Customers);

    private int Dark() => DeadIslands().Sum(Customers);

    private bool Reachable(bool locked) => DeadIslands().Any(island => LiveTies(_work, Trace(_work), island, locked).Any());

    /// <summary>Parts without supply outside the isolated section, the largest first.</summary>
    private List<HashSet<int>> DeadIslands()
    {
        var topology = Trace(_work);
        var seen = new HashSet<int>(_zone);
        var result = new List<HashSet<int>>();
        foreach (var node in _core)
        {
            if (topology.IsLive(node) || seen.Contains(node)) continue;
            var island = Topology.Flood(_model, _work, [node]);
            seen.UnionWith(island);
            if (Customers(island) > 0 && !island.Overlaps(_zone)) result.Add(island);
        }
        return [.. result.OrderByDescending(Customers)];
    }

    /// <summary>Open switches between the island and the live network.</summary>
    private IEnumerable<(Switch Switch, int LiveNode)> LiveTies(bool[] state, Topology topology, HashSet<int> island, bool locked = false)
    {
        foreach (var node in island)
            foreach (var sw in _model.SwitchesAt(node))
            {
                if (state[sw] || !Usable(sw) || !SameVoltage(_model.Switches[sw])) continue;
                var other = _model.OtherNode(sw, node);
                if (!_zone.Contains(node) && !_zone.Contains(other) && topology.IsLive(other) && _locked[other] == locked) yield return (_model.Switches[sw], other);
            }
    }

    private bool SameVoltage(Switch s) => _model.Kv(_model.Branches[s.Branch].From) == _model.Kv(_model.Branches[s.Branch].To);
}
