using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>
/// Writes a network as CIM 100: equipment (EQ), state (SSH) and places (GL) after CGMES 3.0, IEC 61970-600, and a fourth file with what that
/// profile has no place for and the CIM of distribution has: customers, cable types, feeders and settings of protection.
/// </summary>
public static class CimWriter
{
    /// <summary>Tells the import that the names in the file are ours, so that the same network comes back.</summary>
    public const string Authority = "http://smartgrid-dms/cim";
    private const string DistributionProfile = "http://smartgrid-dms/cim/Distribution/1.0";

    public static byte[] Export(GridModel model, DateTime created)
    {
        var network = new CimExport(NetworkRows.Of(model));
        var time = created.ToUniversalTime();
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var part in new[] { network.Equipment, network.State, network.Places, network.Distribution }.Where(p => p.Items.Count > 0))
            {
                using var entry = archive.CreateEntry($"{time:yyyyMMdd'T'HHmm'Z'}_{part.Code}_001.xml", CompressionLevel.Optimal).Open();
                Write(entry, part, network, time);
            }
        return zip.ToArray();
    }

    private static string[] Profiles(CimPart part) => part.Code switch
    {
        "EQ" => ["http://iec.ch/TC57/ns/CIM/CoreEquipment-EU/3.0", "http://iec.ch/TC57/ns/CIM/Operation-EU/3.0", "http://iec.ch/TC57/ns/CIM/ShortCircuit-EU/3.0"],
        "SSH" => ["http://iec.ch/TC57/ns/CIM/SteadyStateHypothesis-EU/3.0"],
        "GL" => ["http://iec.ch/TC57/ns/CIM/GeographicalLocation-EU/3.0"],
        _ => [DistributionProfile],
    };

    private static void Write(Stream stream, CimPart part, CimExport network, DateTime time)
    {
        const string rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#", md = "http://iec.ch/TC57/61970-552/ModelDescription/1#", cim = CimExport.Namespace;
        string Model(CimPart p) => $"urn:uuid:{network.Id("Model", $"{p.Code}/{time:O}")}";

        using var xml = XmlWriter.Create(stream, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) });
        xml.WriteStartElement("rdf", "RDF", rdf);
        xml.WriteAttributeString("xmlns", "cim", null, cim);
        xml.WriteAttributeString("xmlns", "md", null, md);

        xml.WriteStartElement("FullModel", md);
        xml.WriteAttributeString("about", rdf, Model(part));
        void Header(string name, string value) => xml.WriteElementString(name, md, value);
        Header("Model.scenarioTime", $"{time:yyyy-MM-dd'T'HH:mm:ss'Z'}");
        Header("Model.created", $"{time:yyyy-MM-dd'T'HH:mm:ss'Z'}");
        Header("Model.description", network.Name);
        Header("Model.version", "1");
        Header("Model.modelingAuthoritySet", Authority);
        foreach (var profile in Profiles(part)) Header("Model.profile", profile);
        if (part != network.Equipment)
        {
            xml.WriteStartElement("Model.DependentOn", md);
            xml.WriteAttributeString("resource", rdf, Model(network.Equipment));
            xml.WriteEndElement();
        }
        xml.WriteEndElement();

        foreach (var item in part.Items)
        {
            xml.WriteStartElement(item.Type, cim);
            // Something described in EQ is only completed in the other files.
            if (part != network.Equipment && network.Equipment.Has(item.Id)) xml.WriteAttributeString("about", rdf, "#_" + item.Id);
            else xml.WriteAttributeString("ID", rdf, "_" + item.Id);
            foreach (var (name, value, reference) in item.Values)
            {
                xml.WriteStartElement(name, cim);
                if (reference) xml.WriteAttributeString("resource", rdf, value);
                else xml.WriteString(value);
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }
}

internal sealed class CimItem(string type, string id)
{
    public string Type => type;
    public string Id => id;
    public List<(string Name, string Value, bool Reference)> Values { get; } = [];

    public CimItem Set(string name, string? value) { if (!string.IsNullOrEmpty(value)) Values.Add((name, value, false)); return this; }
    public CimItem Set(string name, double? value) => value is { } v ? Set(name, v.ToString("0.##########", CultureInfo.InvariantCulture)) : this;
    public CimItem Set(string name, bool value) => Set(name, value ? "true" : "false");
    public CimItem Link(string name, string id) { Values.Add((name, "#_" + id, true)); return this; }
    public CimItem Choose(string name, string value) { Values.Add((name, CimExport.Namespace + value, true)); return this; }
}

/// <summary>One file: objects in the order in which they were first mentioned.</summary>
internal sealed class CimPart(string code)
{
    private readonly Dictionary<string, CimItem> _items = [];
    public string Code => code;
    public IReadOnlyCollection<CimItem> Items => _items.Values;
    public bool Has(string id) => _items.ContainsKey(id);

    public CimItem Of(string type, string id)
    {
        if (!_items.TryGetValue(id, out var item)) _items.Add(id, item = new(type, id));
        return item;
    }

    /// <summary>The same object as in another file.</summary>
    public CimItem Of(CimItem item) => Of(item.Type, item.Id);
}

/// <summary>The objects of CIM that describe a network.</summary>
internal sealed class CimExport
{
    public const string Namespace = "http://iec.ch/TC57/CIM100#";
    /// <summary>Written where a substation is an ideal source and nobody entered the voltage above it.</summary>
    private const double AssumedHighKv = 110;
    private const string Permanent = "Trajno dozvoljena struja", OneSecond = "Kratkotrajna struja 1 s";

    private sealed record Busbar(string Node, string Level, string Station, double Kv);

    private readonly NetworkFile _file;
    private readonly Dictionary<string, Busbar> _buses = [];
    private readonly Dictionary<string, string> _switches = [];
    private readonly HashSet<string> _sources;

    public CimPart Equipment { get; } = new("EQ");
    public CimPart State { get; } = new("SSH");
    public CimPart Places { get; } = new("GL");
    public CimPart Distribution { get; } = new("DIST");
    public string Name => _file.Name ?? "";

    public CimExport(NetworkFile file)
    {
        (_file, _sources) = (file, [.. file.Sources.Select(s => s.Id!)]);
        General();
        Busbars();
        foreach (var s in file.Sources)
        {
            var (key, bus, low) = ($"{s.Id}, transformator", s.SupplyBus ?? HighBus(s), _buses[s.Id!]);
            Transformer(key, low.Station, Behind(bus, s.SupplyEnd, key), _buses[bus].Kv, low.Node, low.Kv, s.RatedMva!.Value, s.ShortCircuitPercent!.Value);
        }
        Consumption();
        Sections();
        foreach (var c in file.Couplers ?? [])
            Switch(c.End!, c.Id!, Bay(c.Id!, _buses[c.From!].Level), _buses[c.From!].Node, _buses[c.To!].Node, _buses[c.From!].Kv, c.RatedA);
        if (file.Supply is { } supply) Supply(supply);
        Protections();
    }

    /// <summary>The same element of the same network always has the same identifier, so a later export can be compared with this one.</summary>
    public string Id(string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{_file.Name}\n{kind}\n{key}"));
        (hash[6], hash[8]) = ((byte)((hash[6] & 0x0F) | 0x80), (byte)((hash[8] & 0x3F) | 0x80));
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString();
    }

    // ---- building blocks ---------------------------------------------------------------------

    private static string Text(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private CimItem Add(CimPart part, string type, string key, string? name, string? description = null) =>
        part.Of(type, Id(type, key)).Set("IdentifiedObject.mRID", Id(type, key)).Set("IdentifiedObject.name", name)
            .Set("IdentifiedObject.description", description == name ? null : description);

    private CimItem Device(string type, string key, string container, string? name = null, string? description = null)
    {
        var item = Add(Equipment, type, key, name ?? key, description).Link("Equipment.EquipmentContainer", container).Set("Equipment.normallyInService", true);
        State.Of(item).Set("Equipment.inService", true);
        return item;
    }

    private string Terminal(CimItem device, int number, string node)
    {
        var t = Add(Equipment, "Terminal", $"{device.Id}/{number}", $"T{number}").Link("Terminal.ConductingEquipment", device.Id)
            .Link("Terminal.ConnectivityNode", node).Set("ACDCTerminal.sequenceNumber", number);
        State.Of(t).Set("ACDCTerminal.connected", true);
        return t.Id;
    }

    private string Node(string key, string container) =>
        Add(Equipment, "ConnectivityNode", key, key).Link("ConnectivityNode.ConnectivityNodeContainer", container).Id;

    private string BaseVoltage(double kv)
    {
        var id = Id("BaseVoltage", Text(kv));
        if (!Equipment.Has(id)) Add(Equipment, "BaseVoltage", Text(kv), $"{Text(kv)} kV").Set("BaseVoltage.nominalVoltage", kv);
        return id;
    }

    private string Substation(string name, string? description) =>
        Add(Equipment, "Substation", name, name, description).Link("Substation.Region", Id("SubGeographicalRegion", "")).Id;

    private void Bus(string key, string? name, string station, double kv)
    {
        var level = Id("VoltageLevel", $"{station}/{Text(kv)}");
        if (!Equipment.Has(level))
            Add(Equipment, "VoltageLevel", $"{station}/{Text(kv)}", $"{Text(kv)} kV").Link("VoltageLevel.Substation", station).Link("VoltageLevel.BaseVoltage", BaseVoltage(kv));
        var node = Node(key, level);
        Terminal(Device("BusbarSection", key, level, key, name), 1, node);
        _buses[key] = new(node, level, station, kv);
    }

    private bool Geographic => _file.Diagram == DiagramKind.Geographic;

    private void Place(string resource, string key, double? x, double? y)
    {
        if (x is null || y is null) return;
        Path(resource, key, [(x.Value, y.Value)]);
    }

    /// <summary>A place is one point, the route of a line is all of its points from the first terminal to the second.</summary>
    private void Path(string resource, string key, IReadOnlyList<(double X, double Y)> points)
    {
        var location = Add(Places, "Location", key, key).Link("Location.PowerSystemResources", resource).Link("Location.CoordinateSystem", Id("CoordinateSystem", ""));
        for (var i = 0; i < points.Count; i++)
            Places.Of("PositionPoint", Id("PositionPoint", i == 0 ? key : $"{key}/{i + 1}")).Link("PositionPoint.Location", location.Id).Set("PositionPoint.sequenceNumber", i + 1)
                .Set("PositionPoint.xPosition", points[i].X).Set("PositionPoint.yPosition", points[i].Y);
    }

    /// <summary>Places of substations and stations on the map, for the ends of routes.</summary>
    private Dictionary<string, (double X, double Y)> MapPlaces() => _file.Sources.Select(s => (s.Id, X: Geographic ? s.X : s.MapX, Y: Geographic ? s.Y : s.MapY))
        .Concat(_file.Stations.Select(s => (s.Id, X: Geographic ? s.X : s.MapX, Y: Geographic ? s.Y : s.MapY)))
        .Where(p => p.Id is not null && p.X is not null && p.Y is not null).DistinctBy(p => p.Id).ToDictionary(p => p.Id!, p => (p.X!.Value, p.Y!.Value));

    private string Bay(string key, string level) => Add(Equipment, "Bay", key, key).Link("Bay.VoltageLevel", level).Id;

    /// <summary>The node where a line or a transformer begins: behind the apparatus, or the busbar itself when there is none.</summary>
    private string Behind(string bus, SectionEnd? end, string key)
    {
        var b = _buses[bus];
        if (end is null or { Kind: null or SwitchKind.Fixed }) return b.Node;
        var bay = Bay(key, b.Level);
        var node = Node(key, bay);
        Switch(end, key, bay, b.Node, node, b.Kv, null);
        return node;
    }

    private void Switch(SectionEnd end, string key, string bay, string from, string to, double kv, double? ratedA)
    {
        var name = end.Id ?? key;
        var s = Device(end.Kind == SwitchKind.LoadBreak ? "LoadBreakSwitch" : "Breaker", name, bay).Link("ConductingEquipment.BaseVoltage", BaseVoltage(kv))
            .Set("Switch.normalOpen", !end.Closed).Set("Switch.retained", true).Set("Switch.ratedCurrent", ratedA);
        State.Of(s).Set("Switch.open", !end.Closed).Set("Switch.locked", false);
        Terminal(s, 1, from);
        Terminal(s, 2, to);
        _switches[name] = s.Id;
        if (end.Remote)
            Add(Equipment, "Command", name, name).Set("Control.controlType", "SwitchPosition").Link("Control.PowerSystemResource", s.Id)
                .Choose("Control.unitSymbol", "UnitSymbol.none").Choose("Control.unitMultiplier", "UnitMultiplier.none");
    }

    private void Limit(CimItem line, double amps, string kind)
    {
        var set = Add(Equipment, "OperationalLimitSet", $"{line.Id}/{kind}", kind).Link("OperationalLimitSet.Terminal", Id("Terminal", $"{line.Id}/1"));
        var limit = Add(Equipment, "CurrentLimit", $"{line.Id}/{kind}", kind).Link("OperationalLimit.OperationalLimitSet", set.Id)
            .Link("OperationalLimit.OperationalLimitType", Id("OperationalLimitType", kind)).Set("CurrentLimit.normalValue", amps);
        State.Of(limit).Set("CurrentLimit.value", amps);
    }

    /// <param name="regulator">A step voltage regulator at the end of the section. In CIM it is a transformer of the same voltage on both sides,
    /// with a tap changer that holds the voltage after it, between the cable and the apparatus at the end.</param>
    private CimItem Line(string key, string from, string to, SectionEnd? start, SectionEnd? end, double? r, double? x, double bMicroS,
        RegulatorRow? regulator = null, double? ratedA = null)
    {
        var container = Add(Equipment, "Line", key, key).Link("Line.Region", Id("SubGeographicalRegion", ""));
        var line = Device("ACLineSegment", key, container.Id).Link("ConductingEquipment.BaseVoltage", BaseVoltage(_buses[from].Kv))
            .Set("ACLineSegment.r", r).Set("ACLineSegment.x", x).Set("ACLineSegment.bch", bMicroS / 1e6).Set("ACLineSegment.gch", 0);
        Terminal(line, 1, Behind(from, start, $"{key}, početak"));
        var last = Behind(to, end, $"{key}, kraj");
        if (regulator is null) Terminal(line, 2, last);
        else
        {
            var kv = _buses[to].Kv;
            var middle = Node($"{key}, regulator", container.Id);
            Terminal(line, 2, middle);
            var steps = regulator.Steps ?? 16;
            var range = regulator.RangePercent ?? 10;
            Transformer(regulator.Id!, container.Id, middle, kv, last, kv, ratedA is { } a ? Math.Round(Math.Sqrt(3) * kv * a / 1000, 3) : 10, RegulatorUk,
                new(0, regulator.Id, null, null, null, null, range / steps, steps, regulator.TargetPercent ?? 100, Plain, Plain), "Regulator napona");
        }
        return line;
    }

    /// <summary>A regulator has hardly any impedance of its own.</summary>
    private const double RegulatorUk = 0.1;
    private static readonly SectionEnd Plain = new(null, SwitchKind.Fixed, false, true);

    private void Transformer(string key, string station, string highNode, double highKv, string lowNode, double lowKv, double mva, double uk, SupplyTransformerRow? row = null,
        string? description = null)
    {
        var t = Device("PowerTransformer", key, station, key, description);
        var (high, low) = (End(1, highNode, highKv), End(2, lowNode, lowKv));
        if (row is not { Positions: > 0 and var steps }) return;

        var changer = Add(Equipment, "RatioTapChanger", key, key).Link("RatioTapChanger.TransformerEnd", high.End).Set("RatioTapChanger.stepVoltageIncrement", row.StepPercent)
            .Set("TapChanger.lowStep", -steps).Set("TapChanger.neutralStep", 0).Set("TapChanger.normalStep", 0).Set("TapChanger.highStep", steps)
            .Set("TapChanger.neutralU", highKv).Set("TapChanger.ltcFlag", true);
        State.Of(changer).Set("TapChanger.step", 0).Set("TapChanger.controlEnabled", row.TargetPercent is not null);
        if (row.TargetPercent is { } target) changer.Link("TapChanger.TapChangerControl", Regulation("TapChangerControl", key, low.Terminal, target / 100 * lowKv));

        (string End, string Terminal) End(int number, string node, double kv)
        {
            var terminal = Terminal(t, number, node);
            var end = Add(Equipment, "PowerTransformerEnd", $"{key}/{number}", $"{key}, {Text(kv)} kV").Link("PowerTransformerEnd.PowerTransformer", t.Id)
                .Link("TransformerEnd.Terminal", terminal).Link("TransformerEnd.BaseVoltage", BaseVoltage(kv)).Set("TransformerEnd.endNumber", number)
                .Set("PowerTransformerEnd.ratedS", mva).Set("PowerTransformerEnd.ratedU", kv).Set("PowerTransformerEnd.r", 0)
                .Set("PowerTransformerEnd.x", number == 1 ? uk / 100 * kv * kv / mva : 0).Set("PowerTransformerEnd.b", 0).Set("PowerTransformerEnd.g", 0);
            return (end.Id, terminal);
        }
    }

    private string Regulation(string type, string key, string terminal, double kv)
    {
        var control = Add(Equipment, type, key, key).Choose("RegulatingControl.mode", "RegulatingControlModeKind.voltage").Link("RegulatingControl.Terminal", terminal);
        State.Of(control).Set("RegulatingControl.enabled", true).Set("RegulatingControl.discrete", type == "TapChangerControl").Set("RegulatingControl.targetValue", kv)
            .Choose("RegulatingControl.targetValueUnitMultiplier", "UnitMultiplier.k");
        return control.Id;
    }

    private void Infeed(string key, string? name, string bus, double? mva, double? percent)
    {
        var b = _buses[bus];
        var item = Device("ExternalNetworkInjection", key, b.Level, key, name).Set("ExternalNetworkInjection.governorSCD", 0)
            .Set("ExternalNetworkInjection.maxInitialSymShCCurrent", mva * 1000 / (Math.Sqrt(3) * b.Kv));
        var terminal = Terminal(item, 1, b.Node);
        State.Of(item).Set("ExternalNetworkInjection.p", 0).Set("ExternalNetworkInjection.q", 0).Set("ExternalNetworkInjection.referencePriority", 1)
            .Set("RegulatingCondEq.controlEnabled", percent is not null);
        if (percent is { } target) item.Link("RegulatingCondEq.RegulatingControl", Regulation("RegulatingControl", key, terminal, target / 100 * b.Kv));
    }

    // ---- the network -------------------------------------------------------------------------

    private void General()
    {
        var region = Add(Equipment, "GeographicalRegion", "", Name);
        Add(Equipment, "SubGeographicalRegion", "", Name).Link("SubGeographicalRegion.Region", region.Id);
        Add(Equipment, "OperationalLimitType", Permanent, Permanent).Set("OperationalLimitType.isInfiniteDuration", true)
            .Choose("OperationalLimitType.direction", "OperationalLimitDirectionKind.absoluteValue");
        if (_file.Cables.Any(c => c.ShortTimeKa is not null))
            Add(Equipment, "OperationalLimitType", OneSecond, OneSecond).Set("OperationalLimitType.isInfiniteDuration", false).Set("OperationalLimitType.acceptableDuration", 1)
                .Choose("OperationalLimitType.direction", "OperationalLimitDirectionKind.absoluteValue");
        // Places on the map of a network whose diagram is not geographic go out too, as the only coordinates CIM has.
        var places = _file.MapPlaces.Where(p => p.X is not null && p.Y is not null).ToList();
        if (places.Count == 0) return;
        var degrees = places.All(p => Math.Abs(p.X!.Value) <= 180 && Math.Abs(p.Y!.Value) <= 90);
        Add(Places, "CoordinateSystem", "", degrees ? "WGS 84" : "U metrima, kako je upisano u mreži").Set("CoordinateSystem.crsUrn", degrees ? "urn:ogc:def:crs:EPSG::4326" : null);
    }

    private static string HighBus(SourceRow s) => $"{s.Id}, viši napon";

    private void Busbars()
    {
        var stationOf = (_file.Supply?.Buses ?? []).ToDictionary(b => b.Id!, b => b.Station ?? b.Id!);
        var substations = stationOf.Values.Distinct().ToDictionary(name => name, name => Substation(name, null));
        foreach (var b in _file.Supply?.Buses ?? [])
        {
            Bus(b.Id!, b.Name, substations[stationOf[b.Id!]], b.Kv!.Value);
            Place(Id("BusbarSection", b.Id!), $"{b.Id}, VN", b.MapX, b.MapY);
        }

        foreach (var s in _file.Sources)
        {
            var kv = s.Kv ?? _file.NominalKv!.Value;
            // Both sides of a transformer are in one substation.
            if (s.SupplyBus is { } bus) Bus(s.Id!, s.Name, substations[stationOf[bus]], kv);
            else
            {
                var station = Substation(s.Id!, s.Name);
                Bus(HighBus(s), "Napon je pretpostavljen", station, AssumedHighKv);
                Infeed($"{s.Id}, mreža visokog napona", null, HighBus(s), s.SupplyMva, null);
                Bus(s.Id!, s.Name, station, kv);
            }
            Place(Id("BusbarSection", s.Id!), s.Id!, Geographic ? s.X : s.MapX, Geographic ? s.Y : s.MapY);
        }

        var voltages = Voltages();
        foreach (var s in _file.Stations)
        {
            // A station of its own even when it is called like a substation.
            var station = Substation(substations.ContainsKey(s.Id!) ? $"{s.Id}, stanica" : s.Id!, s.Name);
            Bus(s.Id!, s.Name, station, s.Kv ?? voltages.GetValueOrDefault(s.Id!, _file.NominalKv!.Value));
            Place(station, s.Id!, Geographic ? s.X : s.MapX, Geographic ? s.Y : s.MapY);
        }
    }

    /// <summary>A station has the voltage of the substation that supplies it, which is not written in its row.</summary>
    private Dictionary<string, double> Voltages()
    {
        var found = _file.Sources.ToDictionary(s => s.Id!, s => s.Kv ?? _file.NominalKv!.Value);
        var next = _file.Sections.Select(s => (A: s.From!, B: s.To!)).Concat((_file.Couplers ?? []).Select(c => (A: c.From!, B: c.To!)))
            .SelectMany(p => new[] { p, (A: p.B, B: p.A) }).ToLookup(p => p.A, p => p.B);
        var queue = new Queue<string>(found.Keys);
        while (queue.TryDequeue(out var bus))
            foreach (var n in next[bus]) if (found.TryAdd(n, found[bus])) queue.Enqueue(n);
        return found;
    }

    private void Consumption()
    {
        foreach (var s in _file.Stations)
        {
            var b = _buses[s.Id!];
            if (s.PeakKw > 0 || s.Customers > 0)
            {
                var load = Device("ConformLoad", s.Id!, b.Level, $"{s.Id}, potrošnja").Link("ConformLoad.LoadGroup", Group(s.Profile));
                Terminal(load, 1, b.Node);
                State.Of(load).Set("EnergyConsumer.p", s.PeakKw / 1000).Set("EnergyConsumer.q", s.PeakKw / 1000 * Math.Tan(Math.Acos(s.PowerFactor)));
                Distribution.Of(load).Set("EnergyConsumer.customerCount", s.Customers);
            }
            if (s.PvKwp > 0) Solar($"{s.Id}, solarna na krovovima", null, b, s.PvKwp, null, true);
        }
        foreach (var p in _file.Plants ?? []) Solar(p.Id!, p.Name, _buses[p.Station!], p.Kwp!.Value, p.Kw, false);
        foreach (var c in _file.Capacitors ?? []) Capacitor(c.Id!, _buses[c.Station!], c.Kvar!.Value, c.Switched ?? false);
    }

    /// <summary>One section; a bank that can be switched gets a control of the voltage, as it is switched by it.</summary>
    private void Capacitor(string key, Busbar bus, double kvar, bool switched)
    {
        var c = Device("LinearShuntCompensator", key, bus.Level, key).Link("ConductingEquipment.BaseVoltage", BaseVoltage(bus.Kv))
            .Set("ShuntCompensator.maximumSections", 1).Set("ShuntCompensator.normalSections", 1).Set("ShuntCompensator.nomU", bus.Kv)
            .Set("LinearShuntCompensator.bPerSection", kvar / 1000 / (bus.Kv * bus.Kv)).Set("LinearShuntCompensator.gPerSection", 0);
        var terminal = Terminal(c, 1, bus.Node);
        State.Of(c).Set("ShuntCompensator.sections", 1).Set("RegulatingCondEq.controlEnabled", switched);
        if (switched) c.Link("RegulatingCondEq.RegulatingControl", Regulation("RegulatingControl", key, terminal, bus.Kv));
    }

    private string Group(LoadProfile profile)
    {
        var name = CimNames.Profiles.First(p => p.Value == profile).Name;
        var id = Id("ConformLoadGroup", name);
        if (Equipment.Has(id)) return id;
        if (!Equipment.Has(Id("SubLoadArea", "")))
            Add(Equipment, "SubLoadArea", "", Name).Link("SubLoadArea.LoadArea", Add(Equipment, "LoadArea", "", Name).Id);
        return Add(Equipment, "ConformLoadGroup", name, name).Link("LoadGroup.SubLoadArea", Id("SubLoadArea", "")).Id;
    }

    private void Solar(string key, string? name, Busbar bus, double kwp, double? kw, bool roofs)
    {
        var c = Device("PowerElectronicsConnection", key, bus.Level, key, name).Set("Equipment.aggregate", roofs)
            .Set("PowerElectronicsConnection.ratedS", (kw ?? kwp) / 1000).Set("PowerElectronicsConnection.ratedU", bus.Kv);
        Terminal(c, 1, bus.Node);
        State.Of(c).Set("RegulatingCondEq.controlEnabled", false).Set("PowerElectronicsConnection.p", 0).Set("PowerElectronicsConnection.q", 0);
        Device("PhotoVoltaicUnit", key, bus.Level).Link("PowerElectronicsUnit.PowerElectronicsConnection", c.Id)
            .Set("PowerElectronicsUnit.maxP", kwp / 1000).Set("PowerElectronicsUnit.minP", 0);
    }

    private void Sections()
    {
        var cables = _file.Cables.ToDictionary(c => c.Name!);
        foreach (var c in _file.Cables) Add(Distribution, "WireInfo", c.Name!, c.Name).Set("WireInfo.ratedCurrent", c.AmpacityA);
        var routes = (_file.Routes ?? []).Where(r => r.Section is not null && r.X is not null && r.Y is not null).GroupBy(r => r.Section!)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Number ?? double.MaxValue).ThenBy(r => r.Row).Select(r => (r.X!.Value, r.Y!.Value)).ToList());
        var places = routes.Count > 0 ? MapPlaces() : [];
        var regulators = (_file.Regulators ?? []).Where(r => r.Id is not null && r.Section is not null).GroupBy(r => r.Section!).ToDictionary(g => g.Key, g => g.First());
        foreach (var s in _file.Sections)
        {
            var (cable, km) = (cables[s.Cable!], s.LengthKm!.Value);
            var line = Line(s.Id!, s.From!, s.To!, s.Start, s.End, cable.ROhmPerKm * km, cable.XOhmPerKm * km, 0, regulators.GetValueOrDefault(s.Id!), cable.AmpacityA)
                .Set("Conductor.length", km);
            Limit(line, cable.AmpacityA!.Value, Permanent);
            if (cable.ShortTimeKa is { } ka) Limit(line, ka * 1000, OneSecond);
            Distribution.Of(line).Link("PowerSystemResource.AssetDatasheet", Id("WireInfo", cable.Name!));
            if (routes.TryGetValue(s.Id!, out var turns) && places.TryGetValue(s.From!, out var from) && places.TryGetValue(s.To!, out var to))
                Path(line.Id, $"{s.Id}, trasa", [from, .. turns, to]);
            if (s.Feeder is null) continue;
            var start = _sources.Contains(s.From!);
            Add(Distribution, "Feeder", s.Feeder, s.Feeder).Link("Feeder.NormalHeadTerminal", Id("Terminal", $"{line.Id}/{(start ? 1 : 2)}"))
                .Link("Feeder.NormalEnergizingSubstation", _buses[(start ? s.From : s.To)!].Station);
        }
    }

    /// <summary>As <see cref="GridModel.SupplyPlaces"/>: its own place, else of the substation it feeds, else of its station.</summary>
    private Dictionary<string, (double X, double Y)> SupplyPlaces(SupplyFile supply)
    {
        var mv = MapPlaces();
        var places = supply.Buses.Where(b => b.MapX is not null && b.MapY is not null).ToDictionary(b => b.Id!, b => (b.MapX!.Value, b.MapY!.Value));
        foreach (var s in _file.Sources)
            if (s.SupplyBus is { } bus && !places.ContainsKey(bus) && mv.TryGetValue(s.Id!, out var p)) places[bus] = p;
        foreach (var g in supply.Buses.GroupBy(b => b.Station ?? b.Id!))
            if (g.Select(b => b.Id!).FirstOrDefault(places.ContainsKey) is { } known)
                foreach (var b in g) places.TryAdd(b.Id!, places[known]);
        return places;
    }

    private void Supply(SupplyFile supply)
    {
        var routes = (_file.Routes ?? []).Where(r => r.Section is not null && r.X is not null && r.Y is not null).GroupBy(r => r.Section!)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Number ?? double.MaxValue).ThenBy(r => r.Row).Select(r => (r.X!.Value, r.Y!.Value)).ToList());
        var places = routes.Count > 0 ? SupplyPlaces(supply) : [];
        foreach (var l in supply.Lines)
        {
            var line = Line(l.Id!, l.From!, l.To!, l.Start, l.End, l.ROhm, l.XOhm, l.BMicroS);
            if (l.RatedA is { } amps) Limit(line, amps, Permanent);
            if (routes.TryGetValue(l.Id!, out var turns) && places.TryGetValue(l.From!, out var from) && places.TryGetValue(l.To!, out var to))
                Path(line.Id, $"{l.Id}, trasa", [from, .. turns, to]);
        }
        foreach (var t in supply.Transformers)
            Transformer(t.Id!, _buses[t.High!].Station, Behind(t.High!, t.HighEnd, $"{t.Id}, viši napon"), _buses[t.High!].Kv, Behind(t.Low!, t.LowEnd, $"{t.Id}, niži napon"),
                _buses[t.Low!].Kv, t.RatedMva!.Value, t.UkPercent!.Value, t);
        foreach (var i in supply.Infeeds) Infeed(i.Id!, i.Name, i.Bus!, i.ShortCircuitMva, i.VoltagePercent);
    }

    private void Protections()
    {
        foreach (var p in _file.Protections ?? [])
        {
            if (!_switches.TryGetValue(p.Breaker!, out var breaker)) continue;
            Add(Distribution, "CurrentRelay", p.Breaker!, p.Breaker).Link("ProtectionEquipment.ProtectedSwitches", breaker).Set("CurrentRelay.inverseTimeFlag", false)
                .Set("CurrentRelay.currentLimit1", p.PickupA).Set("CurrentRelay.timeDelay1", p.TimeS).Set("CurrentRelay.currentLimit2", p.HighA).Set("CurrentRelay.timeDelay2", p.HighTimeS);
            if (p.BreakingKa is { } ka) Distribution.Of("Breaker", breaker).Set("ProtectedSwitch.breakingCapacity", ka * 1000);
        }
    }
}
