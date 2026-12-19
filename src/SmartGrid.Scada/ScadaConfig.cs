using SmartGrid.Core;

namespace SmartGrid.Scada;

public enum FieldProtocol { Iec104, Dnp3, Iec61850, Iccp }

/// <param name="Row">Row in the file, 0 when the list was made by the program.</param>
/// <param name="MasterAddress">DNP3 only: the link address of this system. The station of a signal is the address of the outstation.</param>
public sealed record ScadaConnection(string Name, string Host, int Port, int Row = 0, FieldProtocol Protocol = FieldProtocol.Iec104, int MasterAddress = 1)
{
    public bool Dnp3 => Protocol == FieldProtocol.Dnp3;
    public bool Iec61850 => Protocol == FieldProtocol.Iec61850;
    /// <summary>ICCP (TASE.2) with the control centre of the transmission system: values only, never a command.</summary>
    public bool Iccp => Protocol == FieldProtocol.Iccp;
}

/// <param name="Station">Common address of the station.</param>
/// <param name="Address">Information object address.</param>
/// <param name="Element">
/// Designation of the switch, section (current), feeder (power), busbar (voltage) or plant (its power). In the 110 and
/// 35 kV network, of the switch, busbar (voltage), and line, transformer, coupler or substation (current and power).
/// </param>
/// <param name="Inverted">0 means closed or active.</param>
/// <param name="Factor">Measured value = received value × factor.</param>
/// <param name="Double">Double command. Only for commands, positions are recognised by the message type.</param>
/// <param name="Select">Select before operate. Only for commands.</param>
public sealed record ScadaSignal(string Connection, int Station, int Address, SignalKind Kind, string Element,
    bool Inverted = false, double Factor = 1, bool Double = true, bool Select = true, int Row = 0, string? Reference = null);

/// <summary>List of signals as agreed with whoever set up the remote stations.</summary>
public sealed record ScadaConfig(IReadOnlyList<ScadaConnection> Connections, IReadOnlyList<ScadaSignal> Signals,
    int ReclosingSeconds = 30, int CommandTimeoutSeconds = 30)
{
    /// <summary>A complete list for the network: the template for a real one, and the wiring of the equipment simulator.</summary>
    public static ScadaConfig Propose(GridModel model)
    {
        var connections = model.Substations.Select(s => new ScadaConnection(s.Name, "", 2404)).ToList();
        var signals = new List<ScadaSignal>();
        var next = new List<int>(new int[model.Substations.Count]);
        var normal = Topology.Trace(model, model.NormalState());

        foreach (var s in model.Switches.Where(s => s.Remote && s.IsOperable))
        {
            Add(s.Bus, 1000, SignalKind.Position, s.Id);
            Add(s.Bus, 3000, SignalKind.Command, s.Id);
            Add(s.Bus, 2000, SignalKind.Indicator, s.Id);
            if (s.Kind == SwitchKind.CircuitBreaker) Add(s.Bus, 4000, SignalKind.Trip, s.Id);
        }
        foreach (var f in model.Feeders)
        {
            var head = model.Switches[f.HeadSwitch];
            Add(head.Bus, 5000, SignalKind.Current, model.Branches[head.Branch].Id);
            Add(head.Bus, 6000, SignalKind.Power, f.Id);
        }
        foreach (var s in model.Substations) Add(s.Bus, 7000, SignalKind.Voltage, model.Buses[s.Bus].Id);
        foreach (var p in model.Plants) Add(p.Bus, 8000, SignalKind.Plant, p.Id);
        if (model.Supply is { } net)
        {
            foreach (var s in net.Switches.Where(s => s.Remote && s.IsOperable))
            {
                Above(s.Bus, 1000, SignalKind.Position, s.Id);
                Above(s.Bus, 3000, SignalKind.Command, s.Id);
                if (s.Kind == SwitchKind.CircuitBreaker) Above(s.Bus, 4000, SignalKind.Trip, s.Id);
            }
            foreach (var e in net.Elements)
            {
                Above(e.From, 5000, SignalKind.Current, e.Id);
                Above(e.From, 6000, SignalKind.Power, e.Id);
            }
            foreach (var b in net.Buses) Above(b.Index, 7000, SignalKind.Voltage, b.Id);
        }
        // One line can be the head of two feeders.
        return new ScadaConfig(connections, [.. signals.DistinctBy(s => (s.Kind, s.Element))], 5);

        void Add(int bus, int group, SignalKind kind, string element)
        {
            var sub = normal.NodeSubstation[bus];
            signals.Add(new ScadaSignal(connections[sub].Name, 1, group * 10 + ++next[sub], kind, element));
        }

        // A 35/10 kV substation is one place, whichever of its busbars is meant.
        void Above(int bus, int group, SignalKind kind, string element)
        {
            var place = model.Supply!.Buses[bus].Place;
            var i = connections.FindIndex(c => string.Equals(c.Name, place, StringComparison.OrdinalIgnoreCase));
            if (i < 0)
            {
                i = connections.Count;
                connections.Add(new ScadaConnection(place, "", 2404));
                next.Add(0);
            }
            signals.Add(new ScadaSignal(connections[i].Name, 1, group * 10 + ++next[i], kind, element));
        }
    }
}

public sealed record ScadaProblem(bool Error, string Place, string Text);

/// <summary>Where a received value belongs.</summary>
public readonly record struct FieldTarget(SignalKind Kind, int Element, bool Inverted, double Factor);

/// <summary>The list of signals connected to the elements of one network.</summary>
public sealed class FieldMap
{
    public required ScadaConfig Config { get; init; }
    /// <summary>The network as the operator can really control it: a switch is remote only when its signals are connected.</summary>
    public required GridModel Model { get; init; }
    public required LiveSetup Setup { get; init; }
    /// <summary>Values per connection, by station and object address.</summary>
    public required IReadOnlyList<IReadOnlyDictionary<(int Station, int Address), FieldTarget>> Values { get; init; }
    /// <summary>Command per switch number, see <see cref="GridModel.SupplySwitchNumber"/>.</summary>
    public required IReadOnlyDictionary<int, (int Connection, CommandPoint Point, bool Inverted)> Commands { get; init; }

    private Dictionary<int, string>? _wiring;

    /// <summary>
    /// Where the command and the position of a switch go, as text. A test of the command holds only while this
    /// stays the same: another address, device or inversion has to be tested again.
    /// </summary>
    public string Wiring(int sw)
    {
        if (_wiring is null)
        {
            var positions = new Dictionary<int, string>();
            for (var c = 0; c < Values.Count; c++)
                foreach (var ((station, address), target) in Values[c])
                    if (target.Kind == SignalKind.Position) positions[target.Element] = $"{Device(c)}/{station}/{address}{(target.Inverted ? "!" : "")}";
            _wiring = Commands.ToDictionary(c => c.Key, c =>
            {
                var (connection, point, inverted) = c.Value;
                return $"komanda {Device(connection)}/{point.Station}/{point.Address}{(point.Double ? "D" : "S")}{(point.Select ? "+" : "")}{(inverted ? "!" : "")}, " +
                    $"položaj {positions.GetValueOrDefault(c.Key, "-")}";
            });
        }
        return _wiring.GetValueOrDefault(sw, "");
        string Device(int connection) => $"{Config.Connections[connection].Host}:{Config.Connections[connection].Port}";
    }

    /// <param name="readOnly">See <see cref="LiveSetup.ReadOnly"/>.</param>
    /// <param name="gated">See <see cref="LiveSetup.Gated"/>.</param>
    /// <summary>In DNP3 the binary and the analog inputs are numbered separately, so the same index can be both.</summary>
    public const int AnalogPoints = 0x1000000;

    /// <summary>How a signal is found among <see cref="Values"/>.</summary>
    public static int Key(bool dnp3, int address, bool measured) => dnp3 && measured ? address | AnalogPoints : address;

    /// <summary>The address in the device, from a key of <see cref="Values"/>.</summary>
    public static int Address(int key) => key & (AnalogPoints - 1);

    public static (FieldMap? Map, IReadOnlyList<ScadaProblem> Problems) Create(ScadaConfig config, GridModel model, bool trial, bool readOnly = false, bool gated = false)
    {
        var problems = new List<ScadaProblem>();
        void Error(string place, string text) => problems.Add(new(true, place, text));
        void Warn(string text) => problems.Add(new(false, L("Spisak signala"), text));

        var connections = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Connections.Count; i++)
        {
            var c = config.Connections[i];
            if (!connections.TryAdd(c.Name, i)) Error(Place(L("Veze"), c.Row), L($"Veza „{c.Name}“ je upisana dva puta."));
            if (!trial && Uri.CheckHostName(c.Host) == UriHostNameType.Unknown) Error(Place(L("Veze"), c.Row), L($"Veza „{c.Name}“ nema ispravnu adresu uređaja."));
            if (c.Port is < 1 or > 65535) Error(Place(L("Veze"), c.Row), L("Port mora da bude od 1 do 65535."));
            if (c.Dnp3 && c.MasterAddress is < 0 or > 65519) Error(Place(L("Veze"), c.Row), L("DNP3 adresa sistema mora da bude od 0 do 65519."));
        }
        if (config.ReclosingSeconds is < 0 or > 600) Error(L("Podešavanja"), L("Čekanje automatskog ponovnog uključenja mora da bude od 0 do 600 sekundi."));
        if (config.CommandTimeoutSeconds is < 5 or > 300) Error(L("Podešavanja"), L("Rok za potvrdu komande mora da bude od 5 do 300 sekundi."));

        var switches = model.Switches.Where(s => s.IsOperable).ToDictionary(s => s.Id, s => s.Index);
        var branches = model.Branches.ToDictionary(b => b.Id, b => b.Index);
        var feeders = model.Feeders.ToDictionary(f => f.Id, f => f.Index);
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index);
        var plants = model.Plants.ToDictionary(p => p.Id, p => p.Index);
        var shared = new SortedSet<string>();
        if (model.Supply is { } net)
        {
            // The designation of the medium-voltage element comes first, as it did before the supply network could be connected.
            void Also(Dictionary<string, int> known, string id, int number)
            {
                if (!known.TryAdd(id, number) && config.Signals.Any(s => s.Element == id)) shared.Add(id);
            }
            foreach (var s in net.Switches.Where(s => s.IsOperable)) Also(switches, s.Id, model.SupplySwitchNumber(s.Index));
            foreach (var b in net.Buses) Also(buses, b.Id, model.SupplyBusNumber(b.Index));
            foreach (var e in net.Elements)
            {
                Also(branches, e.Id, model.SupplyCurrentNumber(e.Index));
                Also(feeders, e.Id, model.SupplyPowerNumber(e.Index));
            }
        }

        var values = config.Connections.Select(_ => new Dictionary<(int, int), FieldTarget>()).ToList();
        var commandAddresses = new HashSet<(int, int, int)>();
        var commands = new Dictionary<int, (int, CommandPoint, bool)>();
        var used = new HashSet<(SignalKind, int)>();
        foreach (var s in config.Signals)
        {
            var place = Place(L("Signali"), s.Row);
            if (!connections.TryGetValue(s.Connection, out var connection)) { Error(place, L($"Veza „{s.Connection}“ ne postoji na listu Veze.")); continue; }
            var dnp3 = config.Connections[connection].Dnp3;
            if (dnp3)
            {
                if (s.Station is < 0 or > 65519) { Error(place, L("DNP3 adresa stanice mora da bude od 0 do 65519.")); continue; }
                if (s.Station == config.Connections[connection].MasterAddress) { Error(place, L("DNP3 adresa stanice je ista kao adresa sistema.")); continue; }
                if (s.Address is < 0 or > 65535) { Error(place, L("DNP3 indeks tačke mora da bude od 0 do 65535.")); continue; }
            }
            else if (s.Station is < 1 or > 65534) { Error(place, L("Adresa stanice mora da bude od 1 do 65534.")); continue; }
            else if (s.Address is < 1 or > 0xFFFFFF) { Error(place, L("Adresa signala mora da bude od 1 do 16777215.")); continue; }
            if (config.Connections[connection].Iec61850 && Iec61850Reference.Problem(s.Reference) is { } wrong) { Error(place, L($"IEC 61850: {wrong}.")); continue; }
            if (config.Connections[connection].Iccp)
            {
                if (s.Kind == SignalKind.Command) { Error(place, L("Preko ICCP veze sistem samo prima vrednosti, pa komanda ne može da ide preko nje.")); continue; }
                if (Tase2Reference.Problem(s.Reference) is { } bad) { Error(place, L($"ICCP: {bad}.")); continue; }
            }
            var (elements, what) = s.Kind switch
            {
                SignalKind.Plant => (plants, L("Elektrana")),
                SignalKind.Current => (branches, L("Deonica ili element 110/35 kV")),
                SignalKind.Power => (feeders, L("Izvod ili element 110/35 kV")),
                SignalKind.Voltage => (buses, L("Stanica ili sabirnica")),
                _ => (switches, L("Aparat")),
            };
            if (!elements.TryGetValue(s.Element, out var element)) { Error(place, L($"{what} „{s.Element}“ ne postoji u mreži.")); continue; }
            if (!used.Add((s.Kind, element))) { Error(place, L($"{Name(s.Kind)} za „{s.Element}“ je već u spisku.")); continue; }
            if (s.Kind == SignalKind.Trip && KindOf(element) != SwitchKind.CircuitBreaker)
            { Error(place, L($"„{s.Element}“ nije prekidač, pa ne može da ima signal zaštite.")); continue; }
            if (s.Kind == SignalKind.Indicator && model.IsSupplySwitch(element))
            { Error(place, L($"„{s.Element}“ je aparat mreže 110 i 35 kV, a indikatori kvara se koriste samo u srednjem naponu.")); continue; }
            if (!double.IsFinite(s.Factor) || s.Factor == 0) { Error(place, L("Faktor ne može da bude 0.")); continue; }

            if (s.Kind == SignalKind.Command)
            {
                if (!model.IsRemote(element)) { Error(place, L($"Aparat „{s.Element}“ je u mreži označen kao ručni, a ima komandu.")); continue; }
                if (!commandAddresses.Add((connection, s.Station, s.Address))) { Error(place, L($"Adresa komande {s.Address} je već upotrebljena.")); continue; }
                commands[element] = (connection, new CommandPoint(s.Station, s.Address, s.Double, s.Select), s.Inverted);
            }
            else if (!values[connection].TryAdd((s.Station, Key(dnp3, s.Address, s.Kind.IsMeasured())), new FieldTarget(s.Kind, element, s.Inverted, s.Factor)))
            {
                Error(place, L($"Adresa signala {s.Address} je već upotrebljena."));
            }
        }

        bool Has(SignalKind kind, int element) => used.Contains((kind, element));
        SwitchKind KindOf(int sw) => model.IsSupplySwitch(sw) ? model.Supply!.Switches[sw - model.Switches.Count].Kind : model.Switches[sw].Kind;
        foreach (var sw in commands.Keys.Where(sw => !Has(SignalKind.Position, sw)))
            Error(L("Signali"), L($"Aparat „{model.SwitchId(sw)}“ ima komandu, a nema položaj. Bez položaja komanda ne može da se potvrdi."));
        if (problems.Any(p => p.Error)) return (null, problems);

        var manual = model.Switches.Where(s => s.IsOperable && s.Remote && !commands.ContainsKey(s.Index)).Select(s => s.Id).ToList();
        if (manual.Count > 0) Warn(L($"Bez komande su, pa se vode kao ručni: {List(manual)}."));
        var silent = model.Feeders.Where(f => !Has(SignalKind.Trip, f.HeadSwitch) || !Has(SignalKind.Position, f.HeadSwitch)).Select(f => f.Id).ToList();
        if (silent.Count > 0) Warn(L($"Izvodi bez položaja prekidača ili signala zaštite: {List(silent)}. Kvar na njima se ne prepoznaje automatski."));
        var unmeasured = model.Feeders.Where(f => !Has(SignalKind.Power, f.Index) && !Has(SignalKind.Current, model.Switches[f.HeadSwitch].Branch)).Select(f => f.Id).ToList();
        if (unmeasured.Count > 0) Warn(L($"Izvodi bez merenja snage i struje: {List(unmeasured)}. Opterećenje se procenjuje samo iz vršne snage stanica."));

        if (model.Supply is { } above)
        {
            var operable = above.Switches.Where(s => s.IsOperable).ToList();
            var entered = operable.Where(s => !Has(SignalKind.Position, model.SupplySwitchNumber(s.Index))).Select(s => s.Id).ToList();
            var local = operable.Where(s => s.Remote && Has(SignalKind.Position, model.SupplySwitchNumber(s.Index)) && !commands.ContainsKey(model.SupplySwitchNumber(s.Index))).Select(s => s.Id).ToList();
            if (entered.Count > 0 && entered.Count == operable.Count)
                Warn(L("Aparati mreže 110 i 35 kV nisu u spisku. Njihove položaje upisuje dispečer, a dok ih ne upiše, važi osnovno uklopno stanje."));
            else if (entered.Count > 0) Warn(L($"Aparati mreže 110 i 35 kV bez položaja: {List(entered)}. Njihove položaje upisuje dispečer."));
            if (local.Count > 0) Warn(L($"Aparati mreže 110 i 35 kV bez komande: {List(local)}. Njima upravlja posada."));
        }
        if (shared.Count > 0) Warn(L($"Iste oznake postoje u srednjem naponu i u mreži 110 i 35 kV: {List([.. shared])}. Signali sa tim oznakama se odnose na srednji napon."));

        var connected = new GridModel
        {
            Name = model.Name, Diagram = model.Diagram, NominalKv = model.NominalKv, Buses = model.Buses, Branches = model.Branches,
            Substations = model.Substations, Feeders = model.Feeders, LowFeeders = model.LowFeeders, Plants = model.Plants, Protections = model.Protections,
            Routes = model.Routes, SupplyRoutes = model.SupplyRoutes, Capacitors = model.Capacitors, Regulators = model.Regulators,
            Switches = [.. model.Switches.Select(s => s with { Remote = commands.ContainsKey(s.Index) })],
            Supply = model.Supply?.WithSwitches([.. model.Supply.Switches.Select(s => s with { Remote = commands.ContainsKey(model.SupplySwitchNumber(s.Index)) })]),
        };
        bool[] Flags(SignalKind kind) => [.. Enumerable.Range(0, model.SwitchCount).Select(sw => Has(kind, sw))];
        return (new FieldMap
        {
            Config = config, Model = connected, Values = values, Commands = commands,
            Setup = new LiveSetup(trial, Flags(SignalKind.Position), Flags(SignalKind.Indicator), Flags(SignalKind.Trip),
                TimeSpan.FromSeconds(config.ReclosingSeconds), TimeSpan.FromSeconds(config.CommandTimeoutSeconds), readOnly, gated),
        }, problems);
    }

    private static string Place(string sheet, int row) => row > 0 ? L($"{sheet}, red {row}") : sheet;

    private static string List(List<string> names) => string.Join(", ", names.Take(10)) + (names.Count > 10 ? L($" i još {names.Count - 10}") : "");

    public static string Name(SignalKind kind) => kind switch
    {
        SignalKind.Position => L("Položaj"),
        SignalKind.Command => L("Komanda"),
        SignalKind.Trip => L("Zaštita"),
        SignalKind.Indicator => L("Indikator kvara"),
        SignalKind.Current => L("Struja"),
        SignalKind.Power => L("Snaga"),
        SignalKind.Plant => L("Snaga elektrane"),
        _ => L("Napon"),
    };
}
