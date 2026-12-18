using System.Text.Json.Serialization;

namespace SmartGrid.Core;

public enum SupplyKind
{
    Line,
    /// <summary>A transformer between two supply busbars, for example 110/35 kV.</summary>
    Transformer,
    /// <summary>A bus coupler between two sections of the same busbar.</summary>
    Coupler,
    /// <summary>The transformer of a medium-voltage substation of the model. Its To is the index of that substation.</summary>
    Substation,
}

/// <summary>A busbar section of a 110 or 35 kV substation.</summary>
/// <param name="Station">Name of the substation, so that its sections can be shown together.</param>
/// <param name="X">Order of the stations on the diagram of this network, not a place.</param>
/// <param name="MapX">Place on the map, east, in the units of <see cref="GridModel.MapPlace"/>. See <see cref="GridModel.SupplyPlaces"/>.</param>
public sealed record SupplyBus(int Index, string Id, string Name, string Station, double Kv, double X = 0, double Y = 0, double? MapX = null, double? MapY = null)
{
    public string Place => Station.Length > 0 ? Station : Name;
}

/// <summary>A line, a transformer or a coupler of the supply network. Every end at a busbar has a switch.</summary>
/// <param name="SwitchTo">-1 for <see cref="SupplyKind.Substation"/>, whose other end is in the medium-voltage model.</param>
/// <param name="ROhm">Series resistance of a line, ohms per phase.</param>
/// <param name="BMicroS">Total shunt susceptance of a line.</param>
/// <param name="RatedA">Thermal limit of a line or a coupler.</param>
/// <param name="TapStepPercent">Voltage change of a transformer per tap position. A higher position raises the To side.</param>
/// <param name="TargetPu">Voltage the automatic regulator holds on the To side, zero when there is no regulator.</param>
public sealed record SupplyElement(int Index, string Id, SupplyKind Kind, int From, int To, int SwitchFrom, int SwitchTo,
    double ROhm = 0, double XOhm = 0, double BMicroS = 0, double RatedA = 0,
    double RatedMva = 0, double UkPercent = 0, double TapStepPercent = 0, int MinTap = 0, int MaxTap = 0, double TargetPu = 0)
{
    public IEnumerable<int> SwitchIndexes => SwitchTo < 0 ? [SwitchFrom] : [SwitchFrom, SwitchTo];
}

public sealed record SupplySwitch(int Index, string Id, int Bus, int Element, SwitchKind Kind, bool Remote, bool NormallyClosed)
{
    public bool IsOperable => Kind != SwitchKind.Fixed;
}

/// <summary>Connection to the transmission network: a source behind its short-circuit power.</summary>
/// <param name="ShortCircuitMva">Zero means a source strong enough to keep its voltage under any load.</param>
public sealed record Infeed(int Index, string Id, string Name, int Bus, double VoltagePu = 1, double ShortCircuitMva = 0);

/// <summary>
/// The 110 and 35 kV network above the medium-voltage substations. It may contain loops and parallel lines.
/// For connectivity every busbar and every element is a node and every switch an edge between them, as in
/// <see cref="GridModel"/>.
/// </summary>
public sealed class SupplyNetwork
{
    public required IReadOnlyList<SupplyBus> Buses { get; init; }
    public required IReadOnlyList<SupplyElement> Elements { get; init; }
    public required IReadOnlyList<SupplySwitch> Switches { get; init; }
    public required IReadOnlyList<Infeed> Infeeds { get; init; }

    private List<int>[]? _switchesAtNode;
    private Dictionary<int, int>? _bySubstation;
    private SupplyLayout? _layout;

    [JsonIgnore] public SupplyLayout Layout => _layout ??= SupplyLayout.Create(this);

    public int NodeCount => Buses.Count + Elements.Count;
    public int ElementNode(int element) => Buses.Count + element;
    public bool IsElementNode(int node) => node >= Buses.Count;

    public IReadOnlyList<int> SwitchesAt(int node)
    {
        var map = _switchesAtNode;
        if (map is null)
        {
            map = Enumerable.Range(0, NodeCount).Select(_ => new List<int>()).ToArray();
            foreach (var s in Switches)
            {
                map[s.Bus].Add(s.Index);
                map[ElementNode(s.Element)].Add(s.Index);
            }
            _switchesAtNode = map;
        }
        return map[node];
    }

    public int OtherNode(int sw, int node)
    {
        var s = Switches[sw];
        return s.Bus == node ? ElementNode(s.Element) : s.Bus;
    }

    /// <summary>The same network with other switches, for example with some of them operated only on the spot.</summary>
    public SupplyNetwork WithSwitches(IReadOnlyList<SupplySwitch> switches) => new() { Buses = Buses, Elements = Elements, Switches = switches, Infeeds = Infeeds };
    /// <summary>The same busbars with other data, for example with places on the map.</summary>
    public SupplyNetwork WithBuses(IReadOnlyList<SupplyBus> buses) => buses.Count == Buses.Count
        ? new() { Buses = buses, Elements = Elements, Switches = Switches, Infeeds = Infeeds } : throw new ArgumentException("Other busbars.", nameof(buses));

    public bool[] NormalState() => [.. Switches.Select(s => s.NormallyClosed)];

    /// <summary>The element that supplies a medium-voltage substation, -1 when the substation is an ideal source.</summary>
    public int ElementOf(int substation)
    {
        var map = _bySubstation ??= Elements.Where(e => e.Kind == SupplyKind.Substation).ToDictionary(e => e.To, e => e.Index);
        return map.TryGetValue(substation, out var e) ? e : -1;
    }

    public SupplySwitch SwitchById(string id) => Switches.First(s => s.Id == id);
    public SupplyElement ElementById(string id) => Elements.First(e => e.Id == id);
    public SupplyBus BusById(string id) => Buses.First(b => b.Id == id);
}

/// <summary>Which busbars and elements of the supply network are energised.</summary>
public sealed class SupplyTopology
{
    /// <summary>Per node: true when connected to an infeed through closed switches.</summary>
    public required bool[] Live { get; init; }
    /// <summary>Per element: true when all its switches are closed and it is energised, so it carries current.</summary>
    public required bool[] Carries { get; init; }

    public static SupplyTopology Trace(SupplyNetwork net, bool[] closed)
    {
        var live = new bool[net.NodeCount];
        var stack = new Stack<int>();
        foreach (var i in net.Infeeds) if (!live[i.Bus]) { live[i.Bus] = true; stack.Push(i.Bus); }
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var sw in net.SwitchesAt(node))
            {
                if (!closed[sw]) continue;
                var next = net.OtherNode(sw, node);
                if (!live[next]) { live[next] = true; stack.Push(next); }
            }
        }
        var carries = net.Elements.Select(e => e.SwitchIndexes.All(sw => closed[sw]) && live[e.From]).ToArray();
        return new SupplyTopology { Live = live, Carries = carries };
    }

    /// <summary>Per medium-voltage substation: true when it has supply. A substation without an element always has.</summary>
    public bool[] Available(GridModel model) =>
        [.. model.Substations.Select(s => model.Supply!.ElementOf(s.Index) is var e && (e < 0 || Carries[e]))];
}

/// <summary>Fluent builder for supply networks, used by tests and samples. Busbar ids of the medium-voltage model are not needed here.</summary>
public sealed class SupplyBuilder
{
    private readonly List<SupplyBus> _buses = [];
    private readonly List<SupplyElement> _elements = [];
    private readonly List<SupplySwitch> _switches = [];
    private readonly List<Infeed> _infeeds = [];
    private readonly Dictionary<string, int> _index = [];

    public SupplyBuilder Bus(string id, string station, double kv, string? name = null)
    {
        _index.Add(id, _buses.Count);
        _buses.Add(new SupplyBus(_buses.Count, id, name ?? id, station, kv));
        return this;
    }

    public SupplyBuilder Infeed(string id, string bus, double shortCircuitMva = 0, double voltagePu = 1)
    {
        _infeeds.Add(new Infeed(_infeeds.Count, id, id, _index[bus], voltagePu, shortCircuitMva));
        return this;
    }

    public SupplyBuilder Line(string id, string from, string to, double rOhm, double xOhm, double ratedA, double bMicroS = 0,
        bool closedFrom = true, bool closedTo = true) =>
        Add(new(_elements.Count, id, SupplyKind.Line, _index[from], _index[to], 0, 0, rOhm, xOhm, bMicroS, ratedA), closedFrom, closedTo);

    public SupplyBuilder Transformer(string id, string hv, string lv, double ratedMva, double ukPercent,
        double stepPercent = 1.5, int taps = 10, double targetPu = 0, bool closed = true) =>
        Add(new(_elements.Count, id, SupplyKind.Transformer, _index[hv], _index[lv], 0, 0,
            RatedMva: ratedMva, UkPercent: ukPercent, TapStepPercent: stepPercent, MinTap: -taps, MaxTap: taps, TargetPu: targetPu), closed, true);

    public SupplyBuilder Coupler(string id, string a, string b, bool closed, double ratedA = 1250) =>
        Add(new(_elements.Count, id, SupplyKind.Coupler, _index[a], _index[b], 0, 0, RatedA: ratedA), closed, true, fixedTo: true);

    /// <summary>Connects substation <paramref name="substation"/> of the medium-voltage model to a busbar.</summary>
    public SupplyBuilder Substation(string id, int substation, string bus, bool closed = true)
    {
        var e = _elements.Count;
        _switches.Add(new SupplySwitch(_switches.Count, id, _index[bus], e, SwitchKind.CircuitBreaker, true, closed));
        _elements.Add(new SupplyElement(e, id, SupplyKind.Substation, _index[bus], substation, _switches.Count - 1, -1));
        return this;
    }

    private SupplyBuilder Add(SupplyElement element, bool closedFrom, bool closedTo, bool fixedTo = false)
    {
        var first = _switches.Count;
        _switches.Add(new SupplySwitch(first, $"{element.Id}/{_buses[element.From].Id}", element.From, element.Index, SwitchKind.CircuitBreaker, true, closedFrom));
        _switches.Add(new SupplySwitch(first + 1, $"{element.Id}/{_buses[element.To].Id}", element.To, element.Index,
            fixedTo ? SwitchKind.Fixed : SwitchKind.CircuitBreaker, !fixedTo, closedTo));
        if (fixedTo) _switches[^1] = _switches[^1] with { Id = $"{_buses[element.To].Id}/{_buses[element.From].Id}" };
        _elements.Add(element with { SwitchFrom = first, SwitchTo = first + 1 });
        return this;
    }

    public SupplyNetwork Build() => new() { Buses = _buses, Elements = _elements, Switches = _switches, Infeeds = _infeeds };
}
