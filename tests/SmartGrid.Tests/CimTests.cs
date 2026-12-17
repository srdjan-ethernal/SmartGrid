using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public class CimTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

    private static CimResult Read(params (string Name, string Text)[] files) =>
        CimNetwork.Import([.. files.Select(f => (f.Name, (Stream)new MemoryStream(Encoding.UTF8.GetBytes(f.Text))))], "izvoz");
    private static CimResult Read(byte[] zip) => CimNetwork.Import([("mreža.zip", new MemoryStream(zip))], "izvoz");
    private static GridModel Good(CimResult read)
    {
        Assert.True(read.Result.Model is not null, string.Join('\n', read.Result.Messages));
        return read.Result.Model!;
    }
    private static string Texts(CimResult read) => string.Join('\n', read.Result.Messages.Select(m => $"{m.Place}: {m.Text}"));
    private static GridModel ThroughExcel(GridModel model) => ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "").Model!;

    // ---- our own files -----------------------------------------------------------------------

    public static TheoryData<string> Networks => ["primer", "napajanje", "elektrane", "zaštita", "velika", "velika sa napajanjem"];

    private static GridModel Create(string name) => name switch
    {
        "primer" => SampleGrid.Create(),
        "napajanje" => SampleGrid.CreateWithSupply(),
        "elektrane" => SampleGrid.CreateWithPlants(),
        "zaštita" => SampleGrid.CreateWithProtection(),
        "velika" => NetworkBuilder.Build(LargeGrid.File(), []).Model!,
        _ => NetworkBuilder.Build(LargeGrid.WithSupply(LargeGrid.File()), []).Model!,
    };

    [Theory, MemberData(nameof(Networks))]
    public void Export_and_import_give_the_same_network(string name)
    {
        // First through Excel, because built-in examples name some elements differently from what any import does.
        var model = ThroughExcel(Create(name));
        var copy = Good(Read(CimWriter.Export(model, Now)));

        // What cannot be carried: how a drawing looks and the kind of consumption where there is none.
        var idle = model.Buses.Where(b => b.PeakKw == 0 && b.Customers == 0).Select(b => b.Id).ToHashSet();
        Assert.Equal([], NetworkComparison.Create(model, copy).Changes
            .Where(c => c.Group != ElementGroup.Network && !(c.Group == ElementGroup.Station && idle.Contains(c.Id) && c.Fields is [{ Name: "Vrsta potrošnje" }]))
            .Select(c => $"{c.Kind} {c.Group} {c.Id}: {string.Join(", ", c.Fields.Select(f => $"{f.Name} {f.Old} -> {f.New}"))}").Take(30));
        Assert.Equal(model.Name, copy.Name);
    }

    [Fact]
    public void Exported_files_have_unique_identifiers_and_no_broken_links()
    {
        var parts = Parts(CimWriter.Export(SampleGrid.CreateWithSupply(), Now));
        // The sample has places on the map, so it has coordinates too.
        Assert.Equal(["DIST", "EQ", "GL", "SSH"], parts.Keys.Order());

        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        var defined = parts.Values.SelectMany(p => p.Elements()).Select(e => (string?)e.Attribute(rdf + "ID")).OfType<string>().ToList();
        Assert.Equal(defined.Count, defined.Distinct().Count());
        var known = defined.Select(id => "#" + id).ToHashSet();
        Assert.All(parts.Values.SelectMany(p => p.Elements()).Where(e => e.Name.LocalName != "FullModel"), e =>
        {
            if ((string?)e.Attribute(rdf + "about") is { } about) Assert.Contains(about, known);
            Assert.All(e.Elements().Select(v => (string?)v.Attribute(rdf + "resource")).Where(r => r?.StartsWith('#') == true), r => Assert.Contains(r!, known));
        });
    }

    [Fact]
    public void Identifiers_stay_the_same_in_a_later_export()
    {
        static string[] Ids(DateTime at) => [.. Parts(CimWriter.Export(SampleGrid.Create(), at))["EQ"].Elements().Skip(1).Select(e => e.FirstAttribute!.Value)];
        Assert.Equal(Ids(Now), Ids(Now.AddDays(30)));
    }

    [Fact]
    public void Coordinates_of_a_geographic_network_are_carried()
    {
        var file = LargeGrid.File(1, 2, 4);
        file = file with
        {
            Diagram = DiagramKind.Geographic,
            Sources = [.. file.Sources.Select((s, i) => s with { X = 20.4 + i, Y = 44.8 })],
            Stations = [.. file.Stations.Select((s, i) => s with { X = 20.5 + i * 0.001, Y = 44.9 })],
        };
        var model = NetworkBuilder.Build(file, []).Model!;
        var zip = CimWriter.Export(model, Now);

        Assert.Contains("EPSG::4326", Parts(zip)["GL"].ToString());
        var copy = Good(Read(zip));
        Assert.Equal(DiagramKind.Geographic, copy.Diagram);
        Assert.Equal(model.Buses.OrderBy(b => b.Id).Select(b => (b.Id, b.X, b.Y)), copy.Buses.OrderBy(b => b.Id).Select(b => (b.Id, b.X, b.Y)));
    }

    private static Dictionary<string, XElement> Parts(byte[] zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip));
        return archive.Entries.ToDictionary(e => e.Name.Split('_')[1], e => { using var s = e.Open(); return XDocument.Load(s).Root!; });
    }

    // ---- files of others ---------------------------------------------------------------------

    /// <summary>Writes CIM the way somebody else might: short identifiers, any version, with or without some of the data.</summary>
    private sealed class Cim(string ns = "http://iec.ch/TC57/2013/CIM-schema-cim16#")
    {
        private readonly StringBuilder _text = new();
        private int _terminals;

        public Cim Add(string type, string id, params string[] values)
        {
            _text.Append($"<cim:{type} rdf:ID=\"_{id}\">");
            if (!values.Any(v => v.StartsWith("IdentifiedObject.name="))) _text.Append($"<cim:IdentifiedObject.name>{id}</cim:IdentifiedObject.name>");
            foreach (var v in values)
            {
                var (name, value) = (v[..v.IndexOf('=')], v[(v.IndexOf('=') + 1)..]);
                _text.Append(value.StartsWith('#') ? $"<cim:{name} rdf:resource=\"#_{value[1..]}\"/>" : $"<cim:{name}>{value}</cim:{name}>");
            }
            _text.Append($"</cim:{type}>\n");
            return this;
        }

        public Cim Device(string type, string id, string[] nodes, params string[] values)
        {
            Add(type, id, values);
            for (var i = 0; i < nodes.Length; i++)
                Add("Terminal", $"T{++_terminals}-{id}-{i + 1}", $"Terminal.ConductingEquipment=#{id}", $"Terminal.ConnectivityNode=#{nodes[i]}", $"ACDCTerminal.sequenceNumber={i + 1}");
            return this;
        }

        public Cim Station(string id, string baseVoltage, params string[] nodes)
        {
            Add("Substation", id).Add("VoltageLevel", $"VL-{id}", $"VoltageLevel.Substation=#{id}", $"VoltageLevel.BaseVoltage=#{baseVoltage}");
            foreach (var n in nodes) Add("ConnectivityNode", n, $"ConnectivityNode.ConnectivityNodeContainer=#VL-{id}");
            return this;
        }

        public override string ToString() =>
            $"<?xml version=\"1.0\"?><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\" xmlns:cim=\"{ns}\">{_text}</rdf:RDF>";
    }

    /// <summary>
    /// TS (110/10 kV) with two systems of busbars, a feeder to station A and on to station B. A supplies its consumers through a transformer.
    /// Every bay has a breaker with a disconnector on each side, as a real export does.
    /// </summary>
    private static Cim Small(bool volts = false, string? normal = "false", string consumption = "EnergyConsumer.p", bool ampacity = true)
    {
        var (u, p, km) = volts ? (1000.0, 1e6, 1000.0) : (1.0, 1.0, 1.0);
        string N(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] Open(bool open = false) => normal is null ? [] : [$"Switch.normalOpen={(open ? "true" : normal)}"];
        var cim = new Cim()
            .Add("BaseVoltage", "BV110", $"BaseVoltage.nominalVoltage={N(110 * u)}").Add("BaseVoltage", "BV10", $"BaseVoltage.nominalVoltage={N(10 * u)}")
            .Add("BaseVoltage", "BV04", $"BaseVoltage.nominalVoltage={N(0.4 * u)}")
            .Station("TS", "BV10", "S1", "S2", "V1", "V2", "V3").Add("VoltageLevel", "TS110", "VoltageLevel.Substation=#TS", "VoltageLevel.BaseVoltage=#BV110")
            .Add("ConnectivityNode", "H", "ConnectivityNode.ConnectivityNodeContainer=#TS110")
            .Station("A", "BV10", "A0", "A1", "A2", "AT").Add("VoltageLevel", "A04", "VoltageLevel.Substation=#A", "VoltageLevel.BaseVoltage=#BV04")
            .Add("ConnectivityNode", "AN", "ConnectivityNode.ConnectivityNodeContainer=#A04").Add("ConnectivityNode", "AN2", "ConnectivityNode.ConnectivityNodeContainer=#A04")
            .Station("B", "BV10", "B0", "B1")
            .Device("PowerTransformer", "TR", ["H", "S1"])
            .Add("PowerTransformerEnd", "TR1", "PowerTransformerEnd.PowerTransformer=#TR", "TransformerEnd.Terminal=#T1-TR-1", $"PowerTransformerEnd.ratedS={N(40 * p)}", $"PowerTransformerEnd.ratedU={N(110 * u)}", "PowerTransformerEnd.x=36.3")
            .Add("PowerTransformerEnd", "TR2", "PowerTransformerEnd.PowerTransformer=#TR", "TransformerEnd.Terminal=#T2-TR-2", $"PowerTransformerEnd.ratedS={N(40 * p)}", $"PowerTransformerEnd.ratedU={N(10 * u)}", "PowerTransformerEnd.x=0")
            .Device("BusbarSection", "Sab1", ["S1"]).Device("BusbarSection", "Sab2", ["S2"])
            // The bay of the feeder: to the first busbar closed, to the second open.
            .Device("Disconnector", "R1", ["S1", "V1"], Open()).Device("Disconnector", "R2", ["S2", "V1"], Open(true))
            .Device("Breaker", "P", ["V1", "V2"], Open()).Device("Disconnector", "R3", ["V2", "V3"], Open())
            .Device("GroundDisconnector", "Z", ["V3"], "Switch.normalOpen=true")
            .Device("ACLineSegment", "V-TS-A", ["V3", "A1"], $"Conductor.length={N(2 * km)}", "ACLineSegment.r=0.4", "ACLineSegment.x=0.2")
            .Device("LoadBreakSwitch", "A-ul", ["A1", "A0"], Open()).Device("LoadBreakSwitch", "A-iz", ["A0", "A2"], Open())
            .Device("Fuse", "A-os", ["A0", "AT"], Open())
            .Device("ACLineSegment", "V-A-B", ["A2", "B1"], $"Conductor.length={N(1 * km)}", "ACLineSegment.r=0.2", "ACLineSegment.x=0.1")
            .Device("Disconnector", "B-ul", ["B1", "B0"], Open())
            .Device("PowerTransformer", "AT1", ["AT", "AN"])
            .Device("ACLineSegment", "NN", ["AN", "AN2"], $"Conductor.length={N(0.2 * km)}", "ACLineSegment.r=0.1")
            .Device("EnergyConsumer", "K1", ["AN"], $"{consumption}={N(0.1 * p)}", "EnergyConsumer.customerCount=40")
            .Device("EnergyConsumer", "K2", ["AN2"], $"{consumption}={N(0.05 * p)}", "EnergyConsumer.customerCount=20")
            .Device("EnergyConsumer", "KB", ["B0"], $"{consumption}={N(0.2 * p)}", $"EnergyConsumer.q={N(0.15 * p)}", "EnergyConsumer.customerCount=80");
        var text = cim.ToString();
        foreach (var (end, node, kv) in new[] { ("AT11", "AT", 10.0), ("AT12", "AN", 0.4) })
        {
            var terminal = System.Text.RegularExpressions.Regex.Match(text, $"_(T\\d+-AT1-{(node == "AT" ? 1 : 2)})\"").Groups[1].Value;
            cim.Add("PowerTransformerEnd", end, "PowerTransformerEnd.PowerTransformer=#AT1", $"TransformerEnd.Terminal=#{terminal}", $"PowerTransformerEnd.ratedU={N(kv * u)}", $"PowerTransformerEnd.ratedS={N(0.63 * p)}");
        }
        if (ampacity)
            cim.Add("OperationalLimitType", "PATL", "OperationalLimitType.limitType=http#LimitTypeKind.patl").Add("OperationalLimitType", "TATL", "OperationalLimitType.limitType=http#LimitTypeKind.tatl")
                .Add("OperationalLimitSet", "L1", "OperationalLimitSet.Equipment=#V-TS-A").Add("OperationalLimitSet", "L2", "OperationalLimitSet.Equipment=#V-A-B")
                .Add("CurrentLimit", "I1", "OperationalLimit.OperationalLimitSet=#L1", "OperationalLimit.OperationalLimitType=#PATL", "CurrentLimit.value=300")
                .Add("CurrentLimit", "I1b", "OperationalLimit.OperationalLimitSet=#L1", "OperationalLimit.OperationalLimitType=#TATL", "CurrentLimit.value=250")
                .Add("CurrentLimit", "I2", "OperationalLimit.OperationalLimitSet=#L2", "OperationalLimit.OperationalLimitType=#PATL", "CurrentLimit.value=200");
        return cim;
    }

    [Fact]
    public void Bays_with_all_their_devices_become_sections_with_one_apparatus_at_each_end()
    {
        var read = Read(("mreža.xml", Small().ToString()));
        var model = Good(read);

        Assert.Equal(["A", "B", "TS"], model.Buses.Select(b => b.Id).Order());
        Assert.Equal(["V-A-B", "V-TS-A"], model.Branches.Select(b => b.Id).Order());
        // The breaker stands for the whole bay, also for the disconnector towards the busbar, which is not a device of its own in the model.
        Assert.Equal([("A-iz", SwitchKind.LoadBreak), ("A-ul", SwitchKind.LoadBreak), ("B-ul", SwitchKind.LoadBreak), ("P", SwitchKind.CircuitBreaker)],
            model.Switches.Where(s => s.IsOperable).Select(s => (s.Id, s.Kind)).Order());
        Assert.All(model.Switches.Where(s => s.IsOperable), s => Assert.True(s.NormallyClosed && !s.Remote));
        var source = Assert.Single(model.Substations);
        Assert.Equal((40, 12), (source.RatedMva, source.ShortCircuitPercent));

        var text = Texts(read);
        Assert.Contains("prema drugom sistemu sabirnica nisu u modelu: R2", text);
        Assert.Contains("Predstavljaju ih: P", text);
        Assert.Contains("ne smeju da prekidaju struju opterećenja: B-ul.", text);
        Assert.Contains("koji su aparati daljinski upravljani", text);
        Assert.Contains("potrošnja u jednom trenutku", text);
    }

    [Fact]
    public void Consumers_behind_the_transformer_are_counted_at_their_station()
    {
        var model = Good(Read(("mreža.xml", Small().ToString())));
        var (a, b) = (model.Buses.First(x => x.Id == "A"), model.Buses.First(x => x.Id == "B"));
        Assert.Equal((150, 60), (a.PeakKw, a.Customers));
        Assert.Equal((200, 80), (b.PeakKw, b.Customers));
        Assert.Equal(0.8, b.PowerFactor, 4);
    }

    [Fact]
    public void Units_are_recognised_from_the_values()
    {
        var (kilo, basic) = (Read(("a.xml", Small().ToString())), Read(("b.xml", Small(volts: true).ToString())));
        Assert.True(NetworkComparison.Create(Good(kilo), Good(basic)).IsEmpty);
        Assert.Contains("napon u kV, snaga u MW, dužina u km", string.Join(' ', kilo.Facts));
        Assert.Contains("napon u V, snaga u W, dužina u m", string.Join(' ', basic.Facts));
    }

    [Fact]
    public void Only_the_limit_without_a_time_is_used()
    {
        var model = Good(Read(("mreža.xml", Small().ToString())));
        Assert.Equal([200, 300], model.Branches.Select(b => b.Cable.AmpacityA).Order());
        var line = model.Branches.First(b => b.Id == "V-TS-A");
        Assert.Equal((2, 0.2, 0.1), (line.LengthKm, line.Cable.ROhmPerKm, line.Cable.XOhmPerKm));
    }

    [Fact]
    public void What_is_missing_can_be_added_in_excel()
    {
        var read = Read(("mreža.xml", Small(consumption: "EnergyConsumer.nepoznato", ampacity: false).ToString()));
        Assert.Null(read.Result.Model);
        Assert.Contains("Dozvoljena struja", Texts(read));
        Assert.Contains("Vršna snaga (kW): nedostaje vrednost. Ukupno 2: A, B.", Texts(read));
        Assert.DoesNotContain(read.Result.Messages, m => m.Place.Contains("red ") || m.Text.Contains("u redu"));

        // The workbook has everything that was read, so only two columns have to be filled in.
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(ExcelNetwork.Export(read.File!)));
        Fill("Stanice", "Vršna snaga (kW)", 100);
        Fill("Vodovi", "Dozvoljena struja (A)", 250);
        using var filled = new MemoryStream();
        book.SaveAs(filled);
        filled.Position = 0;
        var result = ExcelNetwork.Import(filled, "");
        Assert.True(result.Model is not null, string.Join('\n', result.Messages));
        Assert.Equal(200, result.Model!.Buses.Sum(b => b.PeakKw));
        Assert.Contains(result.Model.Switches, s => s is { Id: "P", Kind: SwitchKind.CircuitBreaker });

        void Fill(string name, string column, double value)
        {
            var sheet = book.Worksheet(name);
            var cell = sheet.Row(1).CellsUsed().First(c => c.GetString() == column).Address.ColumnNumber;
            foreach (var row in sheet.RowsUsed().Skip(1)) row.Cell(cell).Value = value;
        }
    }

    [Fact]
    public void Normal_position_comes_from_the_state_only_when_it_is_not_written()
    {
        var eq = Small(normal: null).ToString();
        var ssh = new Cim().ToString().Replace("</rdf:RDF>", "<cim:LoadBreakSwitch rdf:about=\"#_A-iz\"><cim:Switch.open>true</cim:Switch.open></cim:LoadBreakSwitch>"
            + "<cim:Disconnector rdf:about=\"#_R2\"><cim:Switch.open>true</cim:Switch.open></cim:Disconnector></rdf:RDF>");
        var read = Read(("EQ.xml", eq), ("SSH.xml", ssh));
        Assert.Contains("nije upisano osnovno stanje", Texts(read));
        Assert.False(read.File!.Sections.First(s => s.Id == "V-A-B").Start.Closed);

        // With a normal position, the momentary one is only mentioned.
        read = Read(("EQ.xml", Small().ToString()), ("SSH.xml", ssh));
        Assert.True(Good(read).Switches.First(s => s.Id == "A-iz").NormallyClosed);
        Assert.Contains("nisu bili u osnovnom stanju: A-iz.", Texts(read));
    }

    [Fact]
    public void Remote_control_is_known_from_the_commands()
    {
        var cim = Small().Add("Command", "K", "Control.PowerSystemResource=#P");
        Assert.Equal(["P"], Good(Read(("mreža.xml", cim.ToString()))).Switches.Where(s => s.Remote).Select(s => s.Id));
    }

    [Fact]
    public void Solar_plants_are_taken_and_other_machines_are_named()
    {
        var cim = Small()
            .Device("PowerElectronicsConnection", "SE Velika", ["B0"], "PowerElectronicsConnection.ratedS=0.4")
            .Add("PhotoVoltaicUnit", "PV1", "PowerElectronicsUnit.PowerElectronicsConnection=#SE Velika", "PowerElectronicsUnit.maxP=0.5")
            .Device("PowerElectronicsConnection", "Krov", ["B0"], "PowerElectronicsConnection.ratedS=0.01")
            .Add("PhotoVoltaicUnit", "PV2", "PowerElectronicsUnit.PowerElectronicsConnection=#Krov", "PowerElectronicsUnit.maxP=0.01")
            .Device("SynchronousMachine", "Mini hidro", ["B0"], "RotatingMachine.ratedS=0.3");
        var read = Read(("mreža.xml", cim.ToString()));
        var model = Good(read);
        var plant = Assert.Single(model.Plants);
        Assert.Equal(("SE Velika", 500, 400), (plant.Id, plant.Kwp, plant.Kw));
        Assert.Equal(10, model.Buses.First(b => b.Id == "B").PvKwp);
        Assert.Contains("nisu uvezeni: Mini hidro. Ukupno 300 kW.", Texts(read).Replace(',', '.'));
    }

    [Fact]
    public void A_second_transformer_on_the_same_busbar_is_a_source_behind_its_breaker()
    {
        var cim = Small().Add("ConnectivityNode", "S9", "ConnectivityNode.ConnectivityNodeContainer=#VL-TS").Device("PowerTransformer", "TR-2", ["H", "S9"])
            .Device("Breaker", "P-T2", ["S9", "S1"], "Switch.normalOpen=true");
        var text = cim.ToString();
        foreach (var (n, u) in new[] { (1, 110), (2, 10) })
            cim.Add("PowerTransformerEnd", $"X{n}", "PowerTransformerEnd.PowerTransformer=#TR-2", $"PowerTransformerEnd.ratedU={u}", "PowerTransformerEnd.ratedS=40", $"PowerTransformerEnd.x={(n == 1 ? 36.3 : 0):0.0}".Replace(',', '.'),
                $"TransformerEnd.Terminal=#{System.Text.RegularExpressions.Regex.Match(text, $"_(T\\d+-TR-2-{n})\"").Groups[1].Value}");
        var model = Good(Read(("mreža.xml", cim.ToString())));
        Assert.Equal(2, model.Substations.Count);
        var coupler = Assert.Single(model.Branches, b => b.Coupler);
        Assert.Equal((("P-T2"), false), (model.Switches[coupler.SwitchFrom].Id, model.Switches[coupler.SwitchFrom].NormallyClosed));
        Assert.Equal(2, model.Substations.Select(s => s.Name).Distinct().Count());
    }

    // ---- files that cannot be used -----------------------------------------------------------

    [Fact]
    public void Unusable_files_are_explained()
    {
        const string rdf = "xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"";
        string Error(string text) { var read = Read(("x.xml", text)); Assert.Null(read.Result.Model); Assert.Null(read.File); return Assert.Single(read.Result.Errors).Text; }

        Assert.Contains("nije CIM RDF/XML", Error("<svg/>"));
        Assert.Contains("nije ispravan XML", Error("<rdf:RDF"));
        Assert.Contains("nema CIM podataka", Error($"<rdf:RDF {rdf}/>"));
        Assert.Contains("samo razlike", Error($"<rdf:RDF {rdf} xmlns:dm=\"http://iec.ch/TC57/61970-552/DifferenceModel/1#\"><dm:DifferenceModel rdf:about=\"urn:uuid:1\"/></rdf:RDF>"));
        Assert.Contains("Nema veza između elemenata", Error(new Cim().Add("Breaker", "P").ToString()));
        Assert.Contains("Nema transformatora koji napaja srednji napon", Error(Small().ToString().Replace("PowerTransformerEnd.PowerTransformer", "x.y")));
        // Entities can be used to read files of the server or to take all its memory.
        Assert.Contains("nije ispravan XML", Error("<!DOCTYPE r [<!ENTITY a SYSTEM \"file:///c:/windows/win.ini\">]><r>&a;</r>"));
    }

    [Fact]
    public void Archive_without_cim_is_explained()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true)) archive.CreateEntry("slika.png");
        Assert.Contains("nema datoteka .xml ili .rdf", Assert.Single(Read(zip.ToArray()).Result.Errors).Text);
    }

    // ---- rows kept for excel -----------------------------------------------------------------

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Read_rows_are_kept_for_half_an_hour_and_only_for_the_person_who_read_them()
    {
        var (clock, file) = (new Clock(), LargeGrid.File(1, 2, 4));
        var drafts = new Drafts<NetworkFile>(clock);
        var first = drafts.Add("ana", file);
        Assert.Same(file, drafts.Find(first, "ana"));
        Assert.Null(drafts.Find(first, "marko"));
        Assert.Null(drafts.Find(first, null));

        var second = drafts.Add("ana", file);
        Assert.Null(drafts.Find(first, "ana"));
        clock.Now = clock.Now.AddMinutes(31);
        Assert.Null(drafts.Find(second, "ana"));
    }

    [Fact]
    public void Only_a_few_files_are_kept_at_once()
    {
        var clock = new Clock();
        var drafts = new Drafts<NetworkFile>(clock);
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(drafts.Add($"korisnik {i}", LargeGrid.File(1, 2, 4)));
            clock.Now = clock.Now.AddMinutes(1);
        }
        Assert.Equal(4, ids.Select((id, i) => drafts.Find(id, $"korisnik {i}")).Count(f => f is not null));
        Assert.NotNull(drafts.Find(ids[^1], "korisnik 5"));
    }
}
