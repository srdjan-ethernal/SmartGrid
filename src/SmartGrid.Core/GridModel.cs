using System.Text.Json.Serialization;

namespace SmartGrid.Core;

public enum LoadProfile { Residential, Commercial, Industrial }

/// <summary><see cref="Fixed"/> is a cable end without any apparatus, for example a tee joint.</summary>
public enum SwitchKind { CircuitBreaker, LoadBreak, Fixed }

/// <summary>Meaning of the busbar coordinates.</summary>
public enum DiagramKind
{
    /// <summary>One-line diagram drawn by hand, Y grows downwards, substations are vertical busbars.</summary>
    Drawn,
    /// <summary>Map coordinates, Y grows to the north.</summary>
    Geographic,
    /// <summary>No coordinates, the diagram is laid out from the feeder trees.</summary>
    Automatic,
}

/// <summary>Electrical data for a cable type. Values are per phase.</summary>
/// <param name="ShortTimeKa">Short-circuit current that it stands for one second. Zero when it is not known.</param>
public sealed record CableType(string Name, double ROhmPerKm, double XOhmPerKm, double AmpacityA, double ShortTimeKa = 0);

/// <summary>A medium-voltage busbar: the 10 or 20 kV side of a primary substation, or a 10/0.4 kV station.</summary>
/// <param name="X">Coordinate of the diagram, see <see cref="DiagramKind"/>.</param>
/// <param name="Kv">Nominal voltage. Zero means the nominal voltage of the model.</param>
/// <param name="MapX">Place on the map when the diagram is not geographic: east, in degrees or metres. Null when it is not known.</param>
/// <param name="MapY">North, as <paramref name="MapX"/>.</param>
public sealed record Bus(
    int Index, string Id, string Name, double X, double Y, bool IsSource,
    double PeakKw = 0, double PowerFactor = 0.95, int Customers = 0,
    LoadProfile Profile = LoadProfile.Residential, double PvKwp = 0, double Kv = 0, double? MapX = null, double? MapY = null);

/// <summary>A cable section. There is a switch at each end (ring-main-unit layout).</summary>
/// <param name="Coupler">A bus coupler between two busbar sections: no length and no impedance.</param>
public sealed record Branch(
    int Index, string Id, int From, int To, double LengthKm, CableType Cable,
    int SwitchFrom, int SwitchTo, bool Coupler = false);

/// <summary>
/// The way of a cable or a line on the map, between the places of its two stations: the points where it turns, from the
/// station at its start to the one at its end. East and north, like <see cref="GridModel.MapPlace"/>.
/// </summary>
public sealed record CableRoute(int Branch, IReadOnlyList<DiagramPoint> Points);

/// <summary>A switch connects a busbar to one end of a cable section.</summary>
public sealed record Switch(
    int Index, string Id, int Bus, int Branch, SwitchKind Kind, bool Remote, bool NormallyClosed)
{
    public bool IsOperable => Kind != SwitchKind.Fixed;
}

/// <param name="SupplyMva">Short-circuit power on the supply side of the transformer, when there is no model of that network. Zero when it is not known.</param>
public sealed record Substation(int Index, int Bus, string Name, double RatedMva, double ShortCircuitPercent, double SupplyMva = 0)
{
    /// <summary>Transformer series reactance referred to the 10 kV side.</summary>
    public double ReactanceOhm(double nominalKv) =>
        ShortCircuitPercent / 100.0 * nominalKv * nominalKv / RatedMva;
}

public sealed record Feeder(int Index, string Id, int HeadSwitch, int Substation);

/// <summary>
/// A 0.4 kV feeder of a station. The system has no measurements there, so nothing is calculated for it. It tells which
/// customers lose supply together.
/// </summary>
/// <param name="Id">Unique only inside the station.</param>
/// <param name="FuseA">Rated current of the fuse at its beginning, null when it is not known.</param>
public sealed record LowFeeder(string Station, string Id, string Name = "", double? FuseA = null);

/// <summary>A solar plant that the dispatcher knows by name. Small plants on roofs are only a figure of their station, see <see cref="Bus.PvKwp"/>.</summary>
/// <param name="Kwp">Installed power of the panels.</param>
/// <param name="Kw">The most it may deliver into the network. Limits are given in percent of it.</param>
public sealed record PowerPlant(int Index, string Id, string Name, int Bus, double Kwp, double Kw)
{
    /// <summary>What it could deliver when nobody limits it.</summary>
    /// <param name="solar">Fraction of the installed power, see <see cref="Demand.SolarFactor"/>.</param>
    public double PossibleKw(double solar) => Math.Min(Kwp * solar, Kw);
}

/// <summary>A capacitor bank on the medium-voltage busbar of a station.</summary>
/// <param name="Kvar">Reactive power it gives at nominal voltage. It changes with the square of the voltage.</param>
/// <param name="Switched">The dispatcher can switch it on and off. A fixed bank is always on while the station has supply.</param>
public sealed record Capacitor(int Index, string Id, int Bus, double Kvar, bool Switched = false);

/// <summary>
/// A step voltage regulator in a section. It stands at the end of the section away from the supply, whichever way the
/// section is supplied, and holds the voltage after it by itself.
/// </summary>
/// <param name="TargetPu">Voltage it holds after itself.</param>
/// <param name="RangePercent">How far it can raise or lower the voltage.</param>
/// <param name="Steps">Positions on each side of the middle one.</param>
public sealed record LineRegulator(int Index, string Id, int Branch, double TargetPu = 1.0, double RangePercent = 10, int Steps = 16)
{
    public double StepPu => RangePercent / 100 / Steps;
}

/// <summary>
/// Static network description. For connectivity every busbar and every cable section is a node,
/// and every switch is an edge between one busbar node and one cable node. A cable can therefore be
/// live while one of its ends is open, which is how a normally open point really behaves.
/// </summary>
public sealed class GridModel
{
    public string Name { get; init; } = "";
    public DiagramKind Diagram { get; init; }
    public required double NominalKv { get; init; }
    public required IReadOnlyList<Bus> Buses { get; init; }
    public required IReadOnlyList<Branch> Branches { get; init; }
    public required IReadOnlyList<Switch> Switches { get; init; }
    public required IReadOnlyList<Substation> Substations { get; init; }
    public required IReadOnlyList<Feeder> Feeders { get; init; }
    /// <summary>The 110 and 35 kV network that supplies the substations. Null when the substations are ideal sources.</summary>
    public SupplyNetwork? Supply { get; init; }
    /// <summary>Empty when the low-voltage network is not described.</summary>
    public IReadOnlyList<LowFeeder> LowFeeders { get; init; } = [];
    public IReadOnlyList<PowerPlant> Plants { get; init; } = [];
    /// <summary>Settings of circuit breakers. Empty when nobody has entered them, and then nothing is said about the protection.</summary>
    public IReadOnlyList<Protection> Protections { get; init; } = [];
    /// <summary>Routes of the sections that have one. The others are straight lines on the map.</summary>
    public IReadOnlyList<CableRoute> Routes { get; init; } = [];
    /// <summary>Routes of 110 and 35 kV lines, by the index of the element of <see cref="Supply"/>.</summary>
    public IReadOnlyList<CableRoute> SupplyRoutes { get; init; } = [];
    public IReadOnlyList<Capacitor> Capacitors { get; init; } = [];
    public IReadOnlyList<LineRegulator> Regulators { get; init; } = [];

    /// <summary>The same network with other switches, for example with some of them operated only by crews.</summary>
    public GridModel WithSwitches(IReadOnlyList<Switch> switches) => With(switches: switches);
    public GridModel WithSupply(SupplyNetwork? supply) => With(supply: supply);
    public GridModel WithLowFeeders(IReadOnlyList<LowFeeder> feeders) => With(low: feeders);
    public GridModel WithPlants(IReadOnlyList<PowerPlant> plants) => With(plants: plants);
    public GridModel WithProtections(IReadOnlyList<Protection> protections) => With(protections: protections);
    /// <summary>The same busbars with other data, for example with places on the map.</summary>
    public GridModel WithBuses(IReadOnlyList<Bus> buses) => buses.Count == Buses.Count ? With(buses: buses) : throw new ArgumentException("Other busbars.", nameof(buses));
    public GridModel WithRoutes(IReadOnlyList<CableRoute> routes) => With(routes: routes);
    /// <summary>Other lengths and the like; the same sections between the same busbars.</summary>
    public GridModel WithBranches(IReadOnlyList<Branch> branches) =>
        branches.Count == Branches.Count && branches.Zip(Branches).All(x => x.First.From == x.Second.From && x.First.To == x.Second.To)
            ? With(branches: branches) : throw new ArgumentException("Other sections.", nameof(branches));
    public GridModel WithSupplyRoutes(IReadOnlyList<CableRoute> routes) => With(supplyRoutes: routes);
    public GridModel WithVoltageControl(IReadOnlyList<Capacitor> capacitors, IReadOnlyList<LineRegulator> regulators) => With(capacitors: capacitors, regulators: regulators);

    private GridModel With(IReadOnlyList<Switch>? switches = null, IReadOnlyList<LowFeeder>? low = null, IReadOnlyList<PowerPlant>? plants = null,
        IReadOnlyList<Protection>? protections = null, SupplyNetwork? supply = null, IReadOnlyList<Bus>? buses = null, IReadOnlyList<CableRoute>? routes = null,
        IReadOnlyList<CableRoute>? supplyRoutes = null, IReadOnlyList<Capacitor>? capacitors = null, IReadOnlyList<LineRegulator>? regulators = null,
        IReadOnlyList<Branch>? branches = null) => new()
    {
        Name = Name, Diagram = Diagram, NominalKv = NominalKv, Buses = buses ?? Buses, Branches = branches ?? Branches, Switches = switches ?? Switches,
        Substations = Substations, Feeders = Feeders, Supply = supply ?? Supply, LowFeeders = low ?? LowFeeders, Plants = plants ?? Plants, Protections = protections ?? Protections,
        Routes = routes ?? Routes, SupplyRoutes = supplyRoutes ?? SupplyRoutes, Capacitors = capacitors ?? Capacitors, Regulators = regulators ?? Regulators,
    };

    // ---- numbers common to both networks ---------------------------------------------------------
    // Signals, commands and measurements know an element by one number. Elements of the supply network are numbered
    // after those of this network, as sections are numbered after busbars among the nodes.

    /// <summary>Switches of both networks.</summary>
    [JsonIgnore] public int SwitchCount => Switches.Count + (Supply?.Switches.Count ?? 0);
    public bool IsSupplySwitch(int sw) => sw >= Switches.Count;
    public int SupplySwitchNumber(int index) => Switches.Count + index;
    /// <summary>Number of a supply element among the sections, for current.</summary>
    public int SupplyCurrentNumber(int element) => Branches.Count + element;
    /// <summary>Number of a supply element among the feeders, for power.</summary>
    public int SupplyPowerNumber(int element) => Feeders.Count + element;
    /// <summary>Number of a supply busbar among the busbars, for voltage.</summary>
    public int SupplyBusNumber(int bus) => Buses.Count + bus;

    public string SwitchId(int sw) => IsSupplySwitch(sw) ? Supply!.Switches[sw - Switches.Count].Id : Switches[sw].Id;
    public bool IsOperable(int sw) => IsSupplySwitch(sw) ? Supply!.Switches[sw - Switches.Count].IsOperable : Switches[sw].IsOperable;
    public bool IsRemote(int sw) => IsSupplySwitch(sw) ? Supply!.Switches[sw - Switches.Count].Remote : Switches[sw].Remote;
    /// <summary>Name of the station or substation in which the switch stands.</summary>
    public string SwitchPlace(int sw) => IsSupplySwitch(sw) ? Supply!.Buses[Supply.Switches[sw - Switches.Count].Bus].Place : Buses[Switches[sw].Bus].Name;

    /// <summary>The number of a switch, -1 when neither network has it.</summary>
    public int FindSwitch(string id) => Switches.FirstOrDefault(s => s.Id == id)?.Index
        ?? (Supply?.Switches.FirstOrDefault(s => s.Id == id) is { } s ? SupplySwitchNumber(s.Index) : -1);

    private Dictionary<int, Protection>? _protectionOf;
    public Protection? ProtectionOf(int sw) => (_protectionOf ??= Protections.ToDictionary(p => p.Switch)).GetValueOrDefault(sw);

    private Dictionary<int, CableRoute>? _routeOf;
    /// <summary>The points where the section turns on the map, empty for a straight line.</summary>
    public IReadOnlyList<DiagramPoint> RouteOf(int branch) => (_routeOf ??= Routes.ToDictionary(r => r.Branch)).GetValueOrDefault(branch)?.Points ?? [];

    private ILookup<int, PowerPlant>? _plantsAt;
    public IEnumerable<PowerPlant> PlantsAt(int bus) => (_plantsAt ??= Plants.ToLookup(p => p.Bus))[bus];

    private ILookup<string, LowFeeder>? _lowFeeders;
    /// <summary>Low-voltage feeders of a station, in the order of the file.</summary>
    public IEnumerable<LowFeeder> LowFeedersOf(string station) =>
        (_lowFeeders ??= LowFeeders.ToLookup(f => f.Station, StringComparer.OrdinalIgnoreCase))[station];

    private List<int>[]? _switchesAtNode;
    private int[]? _feederByHead;
    private bool[]? _normalState;
    private DiagramLayout? _layout;

    [JsonIgnore] public DiagramLayout Layout => _layout ??= DiagramLayout.Create(this);

    /// <summary>Place of a busbar on the map, east and north, in degrees or metres. Null when it is not known.</summary>
    public DiagramPoint? MapPlace(Bus b) => Diagram == DiagramKind.Geographic ? new(b.X, b.Y) : b is { MapX: { } x, MapY: { } y } ? new(x, y) : null;

    private DiagramPoint?[]? _supplyPlaces;

    /// <summary>
    /// Places of the 110 and 35 kV busbars on the map: their own, else the place of the medium-voltage substation they feed,
    /// else the place of another busbar of the same station. Null where none of these is known.
    /// </summary>
    [JsonIgnore] public IReadOnlyList<DiagramPoint?> SupplyPlaces => _supplyPlaces ??= FindSupplyPlaces();

    private DiagramPoint?[] FindSupplyPlaces()
    {
        if (Supply is not { } net) return [];
        var places = net.Buses.Select(b => b is { MapX: { } x, MapY: { } y } ? new DiagramPoint(x, y) : (DiagramPoint?)null).ToArray();
        foreach (var e in net.Elements.Where(e => e.Kind == SupplyKind.Substation && places[e.From] is null && e.To < Substations.Count))
            places[e.From] = MapPlace(Buses[Substations[e.To].Bus]);
        var byStation = net.Buses.Where(b => places[b.Index] is not null).GroupBy(b => b.Place).ToDictionary(g => g.Key, g => places[g.First().Index]);
        foreach (var b in net.Buses.Where(b => places[b.Index] is null)) places[b.Index] = byStation.GetValueOrDefault(b.Place);
        return places;
    }

    private Dictionary<int, CableRoute>? _supplyRouteOf;
    /// <summary>The points where a 110 or 35 kV line turns on the map, empty for a straight line.</summary>
    public IReadOnlyList<DiagramPoint> SupplyRouteOf(int element) => (_supplyRouteOf ??= SupplyRoutes.ToDictionary(r => r.Branch)).GetValueOrDefault(element)?.Points ?? [];

    private MapLayout? _map;
    private bool _mapMade;
    /// <summary>Null when some busbar has no place on the map.</summary>
    [JsonIgnore] public MapLayout? Map
    {
        get
        {
            if (!_mapMade) (_map, _mapMade) = (MapLayout.Create(this), true);
            return _map;
        }
    }

    public int NodeCount => Buses.Count + Branches.Count;
    public int BranchNode(int branch) => Buses.Count + branch;
    public bool IsBranchNode(int node) => node >= Buses.Count;
    public int BranchOfNode(int node) => node - Buses.Count;
    public int TotalCustomers => Buses.Sum(b => b.Customers);

    public double Kv(int bus) => Buses[bus].Kv > 0 ? Buses[bus].Kv : NominalKv;
    /// <summary>All busbars work at the nominal voltage of the model.</summary>
    [JsonIgnore] public bool IsSingleVoltage => _single ??= Buses.All(b => b.Kv <= 0 || b.Kv == NominalKv);
    private bool? _single;

    public IReadOnlyList<int> SwitchesAt(int node)
    {
        var map = _switchesAtNode;
        if (map is null)
        {
            map = Enumerable.Range(0, NodeCount).Select(_ => new List<int>()).ToArray();
            foreach (var s in Switches)
            {
                map[s.Bus].Add(s.Index);
                map[BranchNode(s.Branch)].Add(s.Index);
            }
            _switchesAtNode = map;
        }
        return map[node];
    }

    public int OtherNode(int switchIndex, int node)
    {
        var s = Switches[switchIndex];
        return s.Bus == node ? BranchNode(s.Branch) : s.Bus;
    }

    /// <summary>Feeder that starts at this switch, or -1.</summary>
    public int FeederOfHead(int sw)
    {
        var map = _feederByHead;
        if (map is null)
        {
            map = new int[Switches.Count];
            Array.Fill(map, -1);
            foreach (var f in Feeders) map[f.HeadSwitch] = f.Index;
            _feederByHead = map;
        }
        return map[sw];
    }

    public bool[] NormalState() => [.. NormalPositions];
    [JsonIgnore] public ReadOnlySpan<bool> NormalPositions => _normalState ??= Switches.Select(s => s.NormallyClosed).ToArray();

    /// <summary>Everything joined to the node without any apparatus in between. It can only be switched as a whole.</summary>
    public HashSet<int> SolidSection(int node) =>
        Topology.Flood(this, NormalState(), [node], sw => !Switches[sw].IsOperable);

    public Switch SwitchById(string id) => Switches.First(s => s.Id == id);
    public Branch BranchById(string id) => Branches.First(b => b.Id == id);
    public Bus BusById(string id) => Buses.First(b => b.Id == id);
}

/// <summary>Small fluent builder so network definitions stay readable.</summary>
public sealed class GridBuilder(double nominalKv, string name = "", DiagramKind diagram = DiagramKind.Drawn)
{
    private readonly List<Bus> _buses = [];
    private readonly List<Branch> _branches = [];
    private readonly List<Switch> _switches = [];
    private readonly List<Substation> _substations = [];
    private readonly List<Feeder> _feeders = [];
    private readonly List<PowerPlant> _plants = [];
    private readonly Dictionary<string, int> _busIndex = [];

    private SupplyNetwork? _supply;

    public GridBuilder Source(string id, string name, double x, double y, double ratedMva, double ukPercent, double kv = 0, double supplyMva = 0)
    {
        AddBus(new Bus(_buses.Count, id, name, x, y, IsSource: true, Kv: kv));
        _substations.Add(new Substation(_substations.Count, _busIndex[id], name, ratedMva, ukPercent, supplyMva));
        return this;
    }

    public GridBuilder Station(string id, string name, double x, double y, double peakKw, int customers,
        LoadProfile profile, double pvKwp = 0, double powerFactor = 0.95, double kv = 0)
    {
        AddBus(new Bus(_buses.Count, id, name, x, y, false, peakKw, powerFactor, customers, profile, pvKwp, kv));
        return this;
    }

    /// <summary>Adds a cable whose first end is a feeder circuit breaker.</summary>
    public GridBuilder Feeder(string id, string from, string to, double km, CableType cable, bool remoteTo = false)
    {
        Section(from, to, km, cable, remoteFrom: true, remoteTo: remoteTo, headBreaker: true);
        var head = _branches[^1].SwitchFrom;
        var substation = _substations.First(s => s.Bus == _busIndex[from]).Index;
        _feeders.Add(new Feeder(_feeders.Count, id, head, substation));
        return this;
    }

    public GridBuilder Section(string from, string to, double km, CableType cable,
        bool remoteFrom = false, bool remoteTo = false, bool openFrom = false, bool openTo = false,
        bool headBreaker = false)
    {
        var branch = _branches.Count;
        var first = _switches.Count;
        var id = $"{from}-{to}";
        _switches.Add(new Switch(first, $"{from}/{to}", _busIndex[from], branch,
            headBreaker ? SwitchKind.CircuitBreaker : SwitchKind.LoadBreak, remoteFrom, !openFrom));
        _switches.Add(new Switch(first + 1, $"{to}/{from}", _busIndex[to], branch,
            SwitchKind.LoadBreak, remoteTo, !openTo));
        _branches.Add(new Branch(branch, id, _busIndex[from], _busIndex[to], km, cable, first, first + 1));
        return this;
    }

    /// <summary>A coupler between two busbar sections, with a breaker at the first one.</summary>
    public GridBuilder Coupler(string a, string b, bool closed = false, double ratedA = 1250)
    {
        var branch = _branches.Count;
        var first = _switches.Count;
        _switches.Add(new Switch(first, $"{a}/{b}", _busIndex[a], branch, SwitchKind.CircuitBreaker, true, closed));
        _switches.Add(new Switch(first + 1, $"{b}/{a}", _busIndex[b], branch, SwitchKind.Fixed, false, true));
        _branches.Add(new Branch(branch, $"{a}-{b}", _busIndex[a], _busIndex[b], 0, new CableType("Spojno polje", 0, 0, ratedA), first, first + 1, Coupler: true));
        return this;
    }

    public GridBuilder Plant(string id, string name, string station, double kwp, double? kw = null)
    {
        _plants.Add(new PowerPlant(_plants.Count, id, name, _busIndex[station], kwp, kw ?? kwp));
        return this;
    }

    public GridBuilder Supply(SupplyNetwork supply) { _supply = supply; return this; }

    public GridModel Build() => new()
    {
        Supply = _supply,
        Name = name,
        Diagram = diagram,
        NominalKv = nominalKv,
        Buses = _buses,
        Branches = _branches,
        Switches = _switches,
        Substations = _substations,
        Feeders = _feeders,
        Plants = _plants,
    };

    private void AddBus(Bus bus)
    {
        _busIndex.Add(bus.Id, bus.Index);
        _buses.Add(bus);
    }
}
