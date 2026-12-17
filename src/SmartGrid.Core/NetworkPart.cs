namespace SmartGrid.Core;

/// <summary>
/// A piece of the network as a model of its own. Trying out hundreds of switch positions then costs the same in a
/// network of thirty stations and of thirty thousand.
/// </summary>
internal sealed class NetworkPart
{
    private readonly int[] _part;

    public GridModel Model { get; }
    /// <summary>For every element of the part, its index in the whole network.</summary>
    public int[] Nodes { get; }
    public int[] Buses { get; }
    public int[] Switches { get; }
    public int[] Substations { get; }

    /// <param name="nodes">What has to be inside. Cables at the edge are taken with both of their ends.</param>
    /// <param name="substations">Only these are sources.</param>
    public NetworkPart(GridModel whole, IEnumerable<int> nodes, IReadOnlyList<int> substations)
    {
        var (buses, branches) = (new SortedSet<int>(), new SortedSet<int>());
        foreach (var node in nodes)
        {
            if (whole.IsBranchNode(node)) { branches.Add(whole.BranchOfNode(node)); continue; }
            buses.Add(node);
            foreach (var sw in whole.SwitchesAt(node)) branches.Add(whole.Switches[sw].Branch);
        }
        foreach (var b in branches) { buses.Add(whole.Branches[b].From); buses.Add(whole.Branches[b].To); }

        _part = new int[whole.NodeCount];
        Array.Fill(_part, -1);
        Buses = [.. buses];
        for (var i = 0; i < Buses.Length; i++) _part[Buses[i]] = i;
        int[] cables = [.. branches];
        for (var i = 0; i < cables.Length; i++) _part[whole.BranchNode(cables[i])] = Buses.Length + i;
        Nodes = [.. Buses, .. cables.Select(whole.BranchNode)];
        // In the order of the whole network, so that equally good choices are decided the same way.
        Switches = [.. cables.SelectMany(b => new[] { whole.Branches[b].SwitchFrom, whole.Branches[b].SwitchTo }).Order()];
        var switchOf = new Dictionary<int, int>(Switches.Length);
        for (var i = 0; i < Switches.Length; i++) switchOf[Switches[i]] = i;
        Substations = [.. substations];
        var substationOf = Substations.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);

        Model = new GridModel
        {
            NominalKv = whole.NominalKv,
            Buses = [.. Buses.Select((b, i) => whole.Buses[b] with { Index = i })],
            Branches = [.. cables.Select((c, i) => whole.Branches[c] is var b ? b with
            {
                Index = i, From = _part[b.From], To = _part[b.To], SwitchFrom = switchOf[b.SwitchFrom], SwitchTo = switchOf[b.SwitchTo],
            } : b)],
            Switches = [.. Switches.Select((s, i) => whole.Switches[s] is var x ? x with { Index = i, Bus = _part[x.Bus], Branch = _part[whole.BranchNode(x.Branch)] - Buses.Length } : x)],
            Substations = [.. Substations.Select((s, i) => whole.Substations[s] with { Index = i, Bus = _part[whole.Substations[s].Bus] })],
            Feeders = [.. Switches.Select(whole.FeederOfHead).Where(f => f >= 0)
                .Select((f, i) => whole.Feeders[f] with { Index = i, HeadSwitch = switchOf[whole.Feeders[f].HeadSwitch], Substation = substationOf.GetValueOrDefault(whole.Feeders[f].Substation, -1) })],
            Protections = whole.Protections.Count == 0 ? [] : [.. Switches.Select(whole.ProtectionOf).OfType<Protection>().Select(p => p with { Switch = switchOf[p.Switch] })],
            Routes = [.. cables.Select((c, i) => (Points: whole.RouteOf(c), Branch: i)).Where(r => r.Points.Count > 0).Select(r => new CableRoute(r.Branch, r.Points))],
        };
    }

    /// <summary>The node in the part, -1 when it is outside.</summary>
    public int NodeOf(int whole) => _part[whole];
}
