using SmartGrid.Core;

namespace SmartGrid.Import;

internal enum CimSwitchKind { Breaker, LoadBreak, Disconnector, Link }

internal sealed record CimSwitch(CimObject Item, CimSwitchKind Kind, int A, int B, bool Closed);

/// <summary>Several devices in a row between two nodes, seen as one.</summary>
internal sealed class CimChain(int a, int b, List<CimSwitch> devices)
{
    public int A => a;
    public int B => b;
    public IReadOnlyList<CimSwitch> Devices => devices;
    public bool Closed { get; } = devices.All(d => d.Closed);
    /// <summary>The device that represents the chain: the open one, otherwise the one that can interrupt the most.</summary>
    public CimSwitch Main { get; } = devices.OrderBy(d => d.Closed).ThenBy(d => d.Kind).First();
    public bool Used { get; set; }
    public int Other(int node) => node == a ? b : a;
}

/// <summary>An end of a line or of a transformer: the busbar it belongs to and what is between them.</summary>
internal sealed class CimEnd(CimObject item, int node, bool connected, bool line)
{
    public CimObject Item => item;
    public bool Line => line;
    /// <summary>Node of the terminal itself.</summary>
    public int Terminal { get; } = node;
    /// <summary>Node of the busbar, the same as the terminal when there is no apparatus.</summary>
    public int Node { get; set; } = node;
    public bool Connected => connected;
    public CimChain? Chain { get; set; }
}

/// <summary>
/// CIM describes a bay with all its devices and every point between them. The model of this application has busbars, and a section
/// with one apparatus at each end. This finds the busbars and joins the devices of every bay into one.
/// </summary>
internal sealed class CimReduction
{
    private readonly int[] _parent;
    private readonly int[] _lineEnds, _feeds, _others;
    private readonly HashSet<int> _busbars;
    private readonly Func<int, bool> _bay;
    private List<CimChain> _chains = [];

    /// <summary>Between two busbars that stay separate.</summary>
    public List<CimChain> Couplers { get; } = [];
    /// <summary>Nodes whose loads are behind an apparatus that is normally open.</summary>
    public HashSet<int> CutOff { get; } = [];
    public List<CimSwitch> Dangling { get; } = [];
    public List<CimSwitch> SpareBusbar { get; } = [];
    public List<CimChain> Joined { get; } = [];

    /// <param name="busbars">Nodes with a busbar section.</param>
    /// <param name="equipment">Nodes with a load, a source or other equipment, once for each.</param>
    /// <param name="bay">Whether the node is inside a bay rather than on a busbar, when the file says so.</param>
    public CimReduction(int nodes, List<CimSwitch> switches, List<CimEnd> ends, HashSet<int> busbars, IEnumerable<int> equipment, Func<int, bool> bay)
    {
        _parent = [.. Enumerable.Range(0, nodes)];
        (_lineEnds, _feeds, _others, _busbars, _bay) = (new int[nodes], new int[nodes], new int[nodes], busbars, bay);
        foreach (var e in ends) (e.Line ? _lineEnds : _feeds)[e.Terminal]++;
        foreach (var n in busbars.Concat(equipment)) _others[n]++;

        _chains = Chains(DropDangling(switches));
        AttachEnds([.. ends.Where(e => e.Connected)]);
        MergeBusbars(ends.Where(e => e.Chain is not null).CountBy(e => e.Node).ToDictionary());
    }

    public int Bus(int node)
    {
        while (_parent[node] != node) node = _parent[node] = _parent[_parent[node]];
        return node;
    }

    private void Merge(int a, int b)
    {
        var (x, y) = (Bus(a), Bus(b));
        if (x != y) _parent[Math.Max(x, y)] = Math.Min(x, y);
    }

    private bool IsPlain(int node) => _lineEnds[node] + _feeds[node] + _others[node] == 0;
    /// <summary>Only the end of one line or transformer is here.</summary>
    private bool IsEnd(int node) => _lineEnds[node] + _feeds[node] == 1 && _others[node] == 0;

    private static List<CimSwitch>[] At(int nodes, IEnumerable<CimSwitch> switches)
    {
        var at = Enumerable.Range(0, nodes).Select(_ => new List<CimSwitch>()).ToArray();
        foreach (var s in switches) { at[s.A].Add(s); at[s.B].Add(s); }
        return at;
    }

    /// <summary>A device with nothing behind it, like the one of a reserve bay or an earthing switch, carries nothing.</summary>
    private List<CimSwitch> DropDangling(List<CimSwitch> switches)
    {
        var at = At(_parent.Length, switches);
        var dropped = new HashSet<CimSwitch>(ReferenceEqualityComparer.Instance);
        var open = new Stack<int>(Enumerable.Range(0, _parent.Length).Where(n => IsPlain(n) && at[n].Count == 1));
        while (open.Count > 0)
        {
            var node = open.Pop();
            if (at[node].Count != 1 || !dropped.Add(at[node][0])) continue;
            var s = at[node][0];
            var next = s.A == node ? s.B : s.A;
            at[node].Clear();
            at[next].Remove(s);
            if (IsPlain(next) && at[next].Count == 1) open.Push(next);
        }
        Dangling.AddRange(dropped);
        return [.. switches.Where(s => !dropped.Contains(s))];
    }

    private List<CimChain> Chains(List<CimSwitch> switches)
    {
        var at = At(_parent.Length, switches);
        var done = new HashSet<CimSwitch>(ReferenceEqualityComparer.Instance);
        var chains = new List<CimChain>();
        bool Passes(int node) => IsPlain(node) && at[node].Count == 2;

        foreach (var first in switches)
        {
            if (!done.Add(first)) continue;
            var devices = new LinkedList<CimSwitch>([first]);
            var nodes = new LinkedList<int>([first.A, first.B]);
            Extend(true);
            Extend(false);
            Add([.. nodes], [.. devices]);

            void Extend(bool forward)
            {
                while (true)
                {
                    var node = forward ? nodes.Last!.Value : nodes.First!.Value;
                    if (!Passes(node)) return;
                    var next = at[node][0] == (forward ? devices.Last!.Value : devices.First!.Value) ? at[node][1] : at[node][0];
                    if (!done.Add(next)) return;
                    var far = next.A == node ? next.B : next.A;
                    if (forward) { devices.AddLast(next); nodes.AddLast(far); }
                    else { devices.AddFirst(next); nodes.AddFirst(far); }
                }
            }
        }
        return chains;

        void Add(List<int> nodes, List<CimSwitch> devices)
        {
            // A station where a line only passes through has a busbar too, although nothing else is on it.
            if (devices.Count > 1 && IsEnd(nodes[0]) && IsEnd(nodes[^1]))
            {
                var middle = Enumerable.Range(1, devices.Count - 1).OrderBy(i => _bay(nodes[i])).ThenBy(i => Math.Abs(2 * i - devices.Count)).First();
                _others[nodes[middle]]++;
                chains.Add(new(nodes[0], nodes[middle], devices[..middle]));
                chains.Add(new(nodes[middle], nodes[^1], devices[middle..]));
            }
            else chains.Add(new(nodes[0], nodes[^1], devices));
        }
    }

    private void AttachEnds(List<CimEnd> ends)
    {
        var at = new Dictionary<int, List<CimChain>>();
        foreach (var c in _chains)
            foreach (var n in new[] { c.A, c.B }.Distinct())
                if (at.TryGetValue(n, out var list)) list.Add(c); else at.Add(n, [c]);
        // Not every tool writes busbar sections, but where three bays meet there is a busbar.
        bool IsBusbar(int node) => _busbars.Contains(node) || at[node].Count > 2;
        // Between a line and a transformer the apparatus belongs to the line.
        foreach (var e in ends.OrderByDescending(e => e.Line))
        {
            if (!IsEnd(e.Terminal) || !at.TryGetValue(e.Terminal, out var chains)) continue;
            if (chains.Count > 1 && chains.All(c => !c.Used && IsBusbar(c.Other(e.Terminal))) && chains.Count(c => c.Closed) == 1)
            {
                // With two systems of busbars a line can be on either. It belongs to the one it is normally on.
                foreach (var c in chains.Where(c => !c.Closed)) { c.Used = true; SpareBusbar.AddRange(c.Devices); }
                chains = [.. chains.Where(c => c.Closed)];
            }
            if (chains is not [{ Used: false } chain] || chain.A == chain.B) continue;
            (e.Chain, e.Node, chain.Used) = (chain, chain.Other(e.Terminal), true);
        }
    }

    private void MergeBusbars(Dictionary<int, int> attached)
    {
        var rest = _chains.Where(c => !c.Used && c.A != c.B).ToList();
        var at = rest.SelectMany(c => new[] { (Node: c.A, Chain: c), (Node: c.B, Chain: c) }).ToLookup(x => x.Node, x => x.Chain);

        // The same when the bay has a breaker and two disconnectors behind it.
        foreach (var node in at.Select(g => g.Key).Where(n => IsPlain(n) && attached.GetValueOrDefault(n) == 1).ToList())
        {
            var mine = at[node].Where(c => !c.Used).ToList();
            if (mine.Where(c => c.Closed).OrderByDescending(c => c.Main.Kind).FirstOrDefault() is not { } closed) continue;
            Join(closed);
            foreach (var c in mine.Where(c => !c.Closed && (c.Main.Kind >= CimSwitchKind.Disconnector || _busbars.Contains(c.Other(node))))) { c.Used = true; SpareBusbar.AddRange(c.Devices); }
        }
        // What is left with one apparatus and no line is a load, a source or the transformer of a station.
        foreach (var node in at.Select(g => g.Key).Where(n => !IsPlain(n) && _lineEnds[n] == 0 && !_busbars.Contains(n) && !attached.ContainsKey(n) && at[n].Count() == 1).ToList())
        {
            var c = at[node].Single();
            if (c.Used) continue;
            if (c.Closed) Join(c);
            else { c.Used = true; CutOff.Add(node); }
        }
        foreach (var c in rest.Where(c => !c.Used && c.Closed && c.Main.Kind >= CimSwitchKind.Disconnector).ToList()) Join(c);
        foreach (var c in rest.Where(c => !c.Used && Bus(c.A) != Bus(c.B))) Couplers.Add(c);

        void Join(CimChain c)
        {
            c.Used = true;
            Merge(c.A, c.B);
            if (c.Devices.Any(d => d.Kind < CimSwitchKind.Disconnector)) Joined.Add(c);
        }
    }
}
