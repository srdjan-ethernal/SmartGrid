using SmartGrid.Core;

namespace SmartGrid.Scada;

/// <param name="Row">Row in the file, 0 when the list was made by the program.</param>
public sealed record ScadaConnection(string Name, string Host, int Port, int Row = 0);

/// <param name="Station">Common address of the station.</param>
/// <param name="Address">Information object address.</param>
/// <param name="Element">Designation of the switch, section (current), feeder (power), busbar (voltage) or plant (its power).</param>
/// <param name="Inverted">0 means closed or active.</param>
/// <param name="Factor">Measured value = received value × factor.</param>
/// <param name="Double">Double command. Only for commands, positions are recognised by the message type.</param>
/// <param name="Select">Select before operate. Only for commands.</param>
public sealed record ScadaSignal(string Connection, int Station, int Address, SignalKind Kind, string Element,
    bool Inverted = false, double Factor = 1, bool Double = true, bool Select = true, int Row = 0);

/// <summary>List of signals as agreed with whoever set up the remote stations.</summary>
public sealed record ScadaConfig(IReadOnlyList<ScadaConnection> Connections, IReadOnlyList<ScadaSignal> Signals,
    int ReclosingSeconds = 30, int CommandTimeoutSeconds = 30)
{
    /// <summary>A complete list for the network: the template for a real one, and the wiring of the equipment simulator.</summary>
    public static ScadaConfig Propose(GridModel model)
    {
        var connections = model.Substations.Select(s => new ScadaConnection(s.Name, "", 2404)).ToList();
        var signals = new List<ScadaSignal>();
        var next = new int[model.Substations.Count];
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
        // One line can be the head of two feeders.
        return new ScadaConfig(connections, [.. signals.DistinctBy(s => (s.Kind, s.Element))], 5);

        void Add(int bus, int group, SignalKind kind, string element)
        {
            var sub = normal.NodeSubstation[bus];
            signals.Add(new ScadaSignal(connections[sub].Name, 1, group * 10 + ++next[sub], kind, element));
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
    /// <summary>Command per switch.</summary>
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
    public static (FieldMap? Map, IReadOnlyList<ScadaProblem> Problems) Create(ScadaConfig config, GridModel model, bool trial, bool readOnly = false, bool gated = false)
    {
        var problems = new List<ScadaProblem>();
        void Error(string place, string text) => problems.Add(new(true, place, text));
        void Warn(string text) => problems.Add(new(false, "Spisak signala", text));

        var connections = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Connections.Count; i++)
        {
            var c = config.Connections[i];
            if (!connections.TryAdd(c.Name, i)) Error(Place("Veze", c.Row), $"Veza „{c.Name}“ je upisana dva puta.");
            if (!trial && Uri.CheckHostName(c.Host) == UriHostNameType.Unknown) Error(Place("Veze", c.Row), $"Veza „{c.Name}“ nema ispravnu adresu uređaja.");
            if (c.Port is < 1 or > 65535) Error(Place("Veze", c.Row), "Port mora da bude od 1 do 65535.");
        }
        if (config.ReclosingSeconds is < 0 or > 600) Error("Podešavanja", "Čekanje automatskog ponovnog uključenja mora da bude od 0 do 600 sekundi.");
        if (config.CommandTimeoutSeconds is < 5 or > 300) Error("Podešavanja", "Rok za potvrdu komande mora da bude od 5 do 300 sekundi.");

        var switches = model.Switches.Where(s => s.IsOperable).ToDictionary(s => s.Id, s => s.Index);
        var branches = model.Branches.ToDictionary(b => b.Id, b => b.Index);
        var feeders = model.Feeders.ToDictionary(f => f.Id, f => f.Index);
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index);
        var plants = model.Plants.ToDictionary(p => p.Id, p => p.Index);

        var values = config.Connections.Select(_ => new Dictionary<(int, int), FieldTarget>()).ToList();
        var commandAddresses = new HashSet<(int, int, int)>();
        var commands = new Dictionary<int, (int, CommandPoint, bool)>();
        var used = new HashSet<(SignalKind, int)>();
        foreach (var s in config.Signals)
        {
            var place = Place("Signali", s.Row);
            if (!connections.TryGetValue(s.Connection, out var connection)) { Error(place, $"Veza „{s.Connection}“ ne postoji na listu Veze."); continue; }
            if (s.Station is < 1 or > 65534) { Error(place, "Adresa stanice mora da bude od 1 do 65534."); continue; }
            if (s.Address is < 1 or > 0xFFFFFF) { Error(place, "Adresa signala mora da bude od 1 do 16777215."); continue; }
            var (elements, what) = s.Kind switch
            {
                SignalKind.Plant => (plants, "Elektrana"),
                SignalKind.Current => (branches, "Deonica"),
                SignalKind.Power => (feeders, "Izvod"),
                SignalKind.Voltage => (buses, "Stanica"),
                _ => (switches, "Aparat"),
            };
            if (!elements.TryGetValue(s.Element, out var element)) { Error(place, $"{what} „{s.Element}“ ne postoji u mreži."); continue; }
            if (!used.Add((s.Kind, element))) { Error(place, $"{Name(s.Kind)} za „{s.Element}“ je već u spisku."); continue; }
            if (s.Kind == SignalKind.Trip && model.Switches[element].Kind != SwitchKind.CircuitBreaker)
            { Error(place, $"„{s.Element}“ nije prekidač, pa ne može da ima signal zaštite."); continue; }
            if (!double.IsFinite(s.Factor) || s.Factor == 0) { Error(place, "Faktor ne može da bude 0."); continue; }

            if (s.Kind == SignalKind.Command)
            {
                if (!model.Switches[element].Remote) { Error(place, $"Aparat „{s.Element}“ je u mreži označen kao ručni, a ima komandu."); continue; }
                if (!commandAddresses.Add((connection, s.Station, s.Address))) { Error(place, $"Adresa komande {s.Address} je već upotrebljena."); continue; }
                commands[element] = (connection, new CommandPoint(s.Station, s.Address, s.Double, s.Select), s.Inverted);
            }
            else if (!values[connection].TryAdd((s.Station, s.Address), new FieldTarget(s.Kind, element, s.Inverted, s.Factor)))
            {
                Error(place, $"Adresa signala {s.Address} je već upotrebljena.");
            }
        }

        bool Has(SignalKind kind, int element) => used.Contains((kind, element));
        foreach (var sw in commands.Keys.Where(sw => !Has(SignalKind.Position, sw)))
            Error("Signali", $"Aparat „{model.Switches[sw].Id}“ ima komandu, a nema položaj. Bez položaja komanda ne može da se potvrdi.");
        if (problems.Any(p => p.Error)) return (null, problems);

        var manual = model.Switches.Where(s => s.IsOperable && s.Remote && !commands.ContainsKey(s.Index)).Select(s => s.Id).ToList();
        if (manual.Count > 0) Warn($"Bez komande su, pa se vode kao ručni: {List(manual)}.");
        var silent = model.Feeders.Where(f => !Has(SignalKind.Trip, f.HeadSwitch) || !Has(SignalKind.Position, f.HeadSwitch)).Select(f => f.Id).ToList();
        if (silent.Count > 0) Warn($"Izvodi bez položaja prekidača ili signala zaštite: {List(silent)}. Kvar na njima se ne prepoznaje automatski.");
        var unmeasured = model.Feeders.Where(f => !Has(SignalKind.Power, f.Index) && !Has(SignalKind.Current, model.Switches[f.HeadSwitch].Branch)).Select(f => f.Id).ToList();
        if (unmeasured.Count > 0) Warn($"Izvodi bez merenja snage i struje: {List(unmeasured)}. Opterećenje se procenjuje samo iz vršne snage stanica.");

        var connected = new GridModel
        {
            Name = model.Name, Diagram = model.Diagram, NominalKv = model.NominalKv, Buses = model.Buses, Branches = model.Branches,
            Substations = model.Substations, Feeders = model.Feeders, Supply = model.Supply, LowFeeders = model.LowFeeders, Plants = model.Plants, Protections = model.Protections,
            Switches = [.. model.Switches.Select(s => s with { Remote = commands.ContainsKey(s.Index) })],
        };
        bool[] Flags(SignalKind kind) => [.. model.Switches.Select(s => Has(kind, s.Index))];
        return (new FieldMap
        {
            Config = config, Model = connected, Values = values, Commands = commands,
            Setup = new LiveSetup(trial, Flags(SignalKind.Position), Flags(SignalKind.Indicator), Flags(SignalKind.Trip),
                TimeSpan.FromSeconds(config.ReclosingSeconds), TimeSpan.FromSeconds(config.CommandTimeoutSeconds), readOnly, gated),
        }, problems);
    }

    private static string Place(string sheet, int row) => row > 0 ? $"{sheet}, red {row}" : sheet;

    private static string List(List<string> names) => string.Join(", ", names.Take(10)) + (names.Count > 10 ? $" i još {names.Count - 10}" : "");

    public static string Name(SignalKind kind) => kind switch
    {
        SignalKind.Position => "Položaj",
        SignalKind.Command => "Komanda",
        SignalKind.Trip => "Zaštita",
        SignalKind.Indicator => "Indikator kvara",
        SignalKind.Current => "Struja",
        SignalKind.Power => "Snaga",
        SignalKind.Plant => "Snaga elektrane",
        _ => "Napon",
    };
}
