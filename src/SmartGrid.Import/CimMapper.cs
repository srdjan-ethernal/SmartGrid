using System.Globalization;
using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>Turns the objects of a CIM document into the rows of a network.</summary>
internal sealed partial class CimMapper(CimDocument cim, List<ImportMessage> messages)
{
    /// <summary>Voltages from here on are the supply network, voltages below one kilovolt belong to a station.</summary>
    private const double HighKv = 30, MediumKv = 1;
    /// <summary>Smaller solar plants are only a part of the figure of their station.</summary>
    private const double NamedPlantKw = 30;

    private sealed record Line(CimObject Item, CimEnd A, CimEnd B);
    private sealed record Transformer(CimObject Item, List<Winding> Windings);
    private sealed record Winding(CimObject Item, double Kv, CimEnd End);
    private sealed record Load(CimObject Item, int Node, double? Kw, double? Kvar, int? Customers, LoadProfile Profile);
    private sealed record Solar(CimObject Item, string? Name, int Node, double Kwp, double? Kw, bool? Aggregate);
    private sealed record Shunt(CimObject Item, string? Name, int Node, double Kvar, bool Switched);

    public List<string> Facts { get; } = [];

    private void Warn(string place, string text) => messages.Add(new(MessageLevel.Warning, place, text));
    private void Error(string place, string text) => messages.Add(new(MessageLevel.Error, place, text));
    private static string Label(CimObject o) => o.Name ?? o.Id;
    private static string List(IEnumerable<CimObject> items) => NetworkBuilder.List(items.Select(Label));

    // ---- units -------------------------------------------------------------------------------

    private double _kv = 1, _ratedKv = 1, _kw = 1000, _mva = 1, _km = 1;
    private bool _perMetre;

    /// <summary>
    /// CGMES writes kV, MW and km. Models made after the distribution profile usually have V, W and m, and some tools mix them. The files do
    /// not say it, so it is recognised from the values and shown to the user.
    /// </summary>
    private void FindUnits()
    {
        if (cim.OfType("BaseVoltage").Max(b => b.Number("BaseVoltage.nominalVoltage")) >= 1500) _kv = 0.001;
        if (cim.OfType("PowerTransformerEnd").Max(e => e.Number("PowerTransformerEnd.ratedU")) >= 1500) _ratedKv = 0.001;
        if (_kv < 1 || _ratedKv < 1) (_kw, _mva, _km) = (0.001, 1e-6, 0.001);
        else if (Median(cim.OfType("ACLineSegment").Select(l => l.Number("Conductor.length"))) > 30) _km = 0.001;
        _perMetre = Median(cim.OfType("PerLengthSequenceImpedance").Select(i => i.Number("PerLengthSequenceImpedance.r"))) < 0.01;
        Facts.Add(L($"Jedinice: napon u {(_kv != _ratedKv ? "kV i V" : _kv == 1 ? "kV" : "V")}, snaga u {(_kw == 1000 ? "MW" : "W")}, dužina u {(_km == 1 ? "km" : "m")}. Prepoznate su po vrednostima."));

        static double? Median(IEnumerable<double?> values) => values.OfType<double>().Where(v => v > 0).Order().ToList() is { Count: > 0 } list ? list[list.Count / 2] : null;
    }

    // ---- connectivity ------------------------------------------------------------------------

    private readonly Dictionary<string, int> _index = [];
    private readonly List<string> _nodes = [];
    private ILookup<string, CimObject> _terminals = null!;
    private bool _nodeBreaker;
    private double[] _nodeKv = [];

    private int Node(CimObject terminal)
    {
        var id = _nodeBreaker ? terminal.Text("Terminal.ConnectivityNode") : terminal.Text("Terminal.TopologicalNode");
        if (id is null) return -1;
        if (!_index.TryGetValue(id, out var i)) { _index.Add(id, i = _nodes.Count); _nodes.Add(id); }
        return i;
    }

    private static bool IsConnected(CimObject terminal) => terminal.Flag("ACDCTerminal.connected", "Terminal.connected") ?? true;

    private List<CimObject> Terminals(CimObject equipment) => [.. _terminals[equipment.Id].OrderBy(t => t.Number("ACDCTerminal.sequenceNumber", "Terminal.sequenceNumber") ?? 0)];
    private int NodeOf(CimObject equipment) => Terminals(equipment) is [var t, ..] && IsConnected(t) ? Node(t) : -1;

    private readonly List<CimObject> _outOfService = [];
    private bool InService(CimObject o)
    {
        if ((o.Flag("Equipment.inService", "Equipment.normallyInService") ?? true) is false) { _outOfService.Add(o); return false; }
        return true;
    }

    private static readonly (string[] Types, CimSwitchKind Kind)[] SwitchTypes =
    [
        (["Breaker", "DisconnectingCircuitBreaker", "Recloser"], CimSwitchKind.Breaker),
        (["LoadBreakSwitch", "Switch", "Sectionaliser", "ProtectedSwitch"], CimSwitchKind.LoadBreak),
        (["Disconnector"], CimSwitchKind.Disconnector),
        (["Fuse", "Jumper"], CimSwitchKind.Link),
    ];

    private List<CimSwitch> ReadSwitches()
    {
        var list = new List<CimSwitch>();
        var (assumed, different) = (0, new List<CimObject>());
        foreach (var (types, kind) in SwitchTypes)
        {
            foreach (var s in cim.OfTypes(types))
            {
                if (Terminals(s) is not [var first, var second, ..] || Node(first) is not (>= 0 and var a) || Node(second) is not (>= 0 and var b) || a == b || !InService(s)) continue;
                var (normal, now) = (s.Flag("Switch.normalOpen"), s.Flag("Switch.open"));
                if (normal is null) assumed++;
                else if (now is not null && now != normal) different.Add(s);
                list.Add(new(s, kind, a, b, !(normal ?? now ?? false) && (normal is not null || (IsConnected(first) && IsConnected(second)))));
            }
        }
        if (assumed > 0)
            Warn(L("Osnovno stanje"), L($"Za {assumed} aparata nije upisano osnovno stanje (normalOpen). Uzet je položaj iz datoteke SSH, a gde ni njega nema, uključen. Proveri ga pre odobravanja."));
        if (different.Count > 0)
            Warn(L("Osnovno stanje"), L($"U trenutku izvoza nisu bili u osnovnom stanju: {List(different)}. Uzeto je osnovno stanje."));
        return list;
    }

    private CimEnd End(CimObject item, CimObject terminal, bool line) => new(item, Node(terminal), IsConnected(terminal), line);

    private List<Line> ReadLines()
    {
        var list = new List<Line>();
        var half = new List<CimObject>();
        foreach (var l in cim.OfType("ACLineSegment"))
        {
            if (!InService(l)) continue;
            if (Terminals(l) is [var a, var b, ..] && Node(a) >= 0 && Node(b) >= 0) list.Add(new(l, End(l, a, true), End(l, b, true)));
            else half.Add(l);
        }
        if (half.Count > 0) Warn(L("Vodovi"), L($"Nisu povezani na oba kraja, pa nisu uvezeni: {List(half)}."));
        return list;
    }

    private List<Transformer> ReadTransformers()
    {
        var ends = cim.OfType("PowerTransformerEnd").ToLookup(e => e.Text("PowerTransformerEnd.PowerTransformer") ?? "");
        var list = new List<Transformer>();
        foreach (var t in cim.OfType("PowerTransformer"))
        {
            if (!InService(t)) continue;
            var windings = new List<Winding>();
            foreach (var e in ends[t.Id])
                if (cim[e.Text("TransformerEnd.Terminal")] is { } terminal && Node(terminal) >= 0) windings.Add(new(e, 0, End(t, terminal, false)));
            if (windings.Count > 1) list.Add(new(t, windings));
        }
        return list;
    }

    private static double Round(double kv) => Math.Round(kv, 3);

    /// <summary>Step voltage regulators found in the file, by the line whose section they stand on.</summary>
    private readonly List<(CimObject Line, CimObject Item, double? TargetPercent, double RangePercent, double Steps)> _regulators = [];

    /// <summary>
    /// A transformer of the same medium voltage on both sides, with a tap changer, right at the end of a line, is a step voltage regulator. In
    /// the model it belongs to the section: the line goes on to the other side of it, and the regulator is remembered for that section.
    /// </summary>
    private (List<Line>, List<Transformer>) FuseRegulators(List<Line> lines, List<Transformer> transformers, List<CimSwitch> switches, HashSet<int> busbars)
    {
        var changers = cim.OfType("RatioTapChanger").ToLookup(c => c.Text("RatioTapChanger.TransformerEnd") ?? "");
        var used = switches.SelectMany(sw => new[] { sw.A, sw.B }).Concat(busbars).ToHashSet();
        var ends = lines.SelectMany(l => new[] { (Line: l, End: l.A), (Line: l, End: l.B) }).ToLookup(x => x.End.Terminal);
        var (fused, kept) = (new Dictionary<CimObject, Line>(ReferenceEqualityComparer.Instance), new List<Transformer>());
        foreach (var t in transformers)
        {
            var changer = t.Windings.SelectMany(w => changers[w.Item.Id]).FirstOrDefault();
            if (t.Windings is not [var a, var b] || changer is null || a.Kv is < MediumKv or >= HighKv || Math.Abs(a.Kv - b.Kv) > 0.02 * a.Kv) { kept.Add(t); continue; }
            // The side where only one line ends, and nothing else is.
            var (near, far) = Alone(a) ? (a, b) : Alone(b) ? (b, a) : (null, null);
            if (near is null || far is null) { kept.Add(t); continue; }
            var (line, end) = ends[near.End.Terminal].Single();
            var current = fused.TryGetValue(line.Item, out var f) ? f : line;
            var moved = new CimEnd(line.Item, far.End.Terminal, end.Connected && far.End.Connected, true);
            fused[line.Item] = ReferenceEquals(end, line.A) ? current with { A = moved } : current with { B = moved };
            var low = changer.Number("TapChanger.lowStep") ?? 0;
            var high = changer.Number("TapChanger.highStep") ?? 0;
            var neutral = changer.Number("TapChanger.neutralStep") ?? Math.Round((low + high) / 2);
            var steps = Math.Max(1, Math.Min(high - neutral, neutral - low));
            var step = Math.Abs(changer.Number("RatioTapChanger.stepVoltageIncrement") ?? 0.625);
            var control = cim[changer.Text("TapChanger.TapChangerControl")];
            _regulators.Add((line.Item, t.Item, Percent(control, far.Kv), Math.Round(step * steps, 3), steps));

            bool Alone(Winding w) => ends[w.End.Terminal].Count() == 1 && !used.Contains(w.End.Terminal)
                && transformers.Count(x => x.Windings.Any(v => v.End.Terminal == w.End.Terminal)) == 1;
        }
        return ([.. lines.Select(l => fused.GetValueOrDefault(l.Item) ?? l)], kept);
    }

    /// <summary>Everything joined by lines and switches has one voltage, so one good entry is enough for the whole part.</summary>
    private void FindVoltages(List<CimSwitch> switches, List<Line> lines, List<Transformer> transformers)
    {
        var parent = Enumerable.Range(0, _nodes.Count).ToArray();
        int Root(int n) { while (parent[n] != n) n = parent[n] = parent[parent[n]]; return n; }
        foreach (var s in switches) parent[Root(s.A)] = Root(s.B);
        foreach (var l in lines) parent[Root(l.A.Terminal)] = Root(l.B.Terminal);

        var votes = new Dictionary<int, List<(int Trust, double Kv)>>();
        void Vote(int node, int trust, double? kv)
        {
            if (node < 0 || node >= parent.Length || kv is not > 0) return;
            if (!votes.TryGetValue(Root(node), out var list)) votes.Add(Root(node), list = []);
            list.Add((trust, Round(kv.Value)));
        }
        double? Base(string? id) => cim[id]?.Number("BaseVoltage.nominalVoltage") * _kv;
        for (var n = 0; n < _nodes.Count; n++)
        {
            Vote(n, 0, Base(VoltageLevel(cim[_nodes[n]])?.Text("VoltageLevel.BaseVoltage")));
            Vote(n, 1, Base(cim[_nodes[n]]?.Text("TopologicalNode.BaseVoltage")));
        }
        foreach (var t in _terminals.SelectMany(g => g))
            if (cim[t.Text("Terminal.ConductingEquipment")] is { } e) Vote(Node(t), 1, Base(e.Text("ConductingEquipment.BaseVoltage")));
        foreach (var w in transformers.SelectMany(t => t.Windings)) Vote(w.End.Terminal, 2, Base(w.Item.Text("TransformerEnd.BaseVoltage")) ?? w.Item.Number("PowerTransformerEnd.ratedU") * _ratedKv);

        var found = votes.ToDictionary(v => v.Key, v =>
        {
            var best = v.Value.Min(x => x.Trust);
            return v.Value.Where(x => x.Trust == best).CountBy(x => x.Kv).MaxBy(x => x.Value).Key;
        });
        _nodeKv = [.. Enumerable.Range(0, _nodes.Count).Select(n => found.GetValueOrDefault(Root(n)))];
        foreach (var v in votes.Where(v => v.Value.Where(x => x.Trust < 2).Select(x => x.Kv).Distinct().Count() > 1))
            Warn(L("Napon"), L($"Povezani delovi mreže imaju različit upisan napon ({string.Join(" i ", v.Value.Where(x => x.Trust < 2).Select(x => x.Kv).Distinct().Order().Select(kv => $"{kv:0.###}"))} kV), kod čvora {Label(cim[_nodes[v.Key]] ?? new(_nodes[v.Key], ""))}. Uzeto je {found[v.Key]:0.###} kV."));
        if (Enumerable.Range(0, _nodes.Count).Count(n => _nodeKv[n] == 0) is > 0 and var unknown) Warn(L("Napon"), L($"Za {unknown} čvorova nije upisan napon, pa taj deo nije uvezen."));
    }

    // ---- containers --------------------------------------------------------------------------

    private CimObject? Container(CimObject? item) =>
        cim[item?.Text("ConnectivityNode.ConnectivityNodeContainer", "TopologicalNode.ConnectivityNodeContainer", "Equipment.EquipmentContainer", "Equipment.MemberOf_EquipmentContainer", "Bay.VoltageLevel", "VoltageLevel.Substation", "Bay.Substation")];

    private CimObject? Up(CimObject? item, string type)
    {
        for (var (c, depth) = (item, 0); c is not null && depth < 6; c = Container(c), depth++) if (c.Type == type) return c;
        return null;
    }

    private CimObject? VoltageLevel(CimObject? item) => Up(item, "VoltageLevel");
    private CimObject? Substation(CimObject? item) => Up(item, "Substation");

    // ---- the whole network -------------------------------------------------------------------

    public NetworkFile? Map(string fallbackName)
    {
        _own = cim.OfType("FullModel").FirstOrDefault(m => m.Text("Model.modelingAuthoritySet") == CimWriter.Authority);
        Facts.Add(L($"{VersionName(cim.Version!)}, objekata: {cim.Count:N0}.{(_own is null ? "" : L(" Datoteku je napravila ova aplikacija."))}"));
        FindUnits();
        _terminals = cim.OfType("Terminal").ToLookup(t => t.Text("Terminal.ConductingEquipment") ?? "");
        _nodeBreaker = cim.OfType("Terminal").Any(t => t.Text("Terminal.ConnectivityNode") is not null);
        if (!_nodeBreaker && !cim.OfType("Terminal").Any(t => t.Text("Terminal.TopologicalNode") is not null))
        {
            Error(L("Datoteka"), L("Nema veza između elemenata (Terminal.ConnectivityNode ili Terminal.TopologicalNode). Ako je model podeljen na više datoteka, izaberi ih sve odjednom, na primer EQ, SSH i TP."));
            return null;
        }

        foreach (var t in cim.OfType("Terminal")) Node(t);
        var (switches, lines, transformers) = (ReadSwitches(), ReadLines(), ReadTransformers());
        var loads = ReadLoads();
        var solar = ReadSolar();
        var shunts = ReadShunts();
        var busbars = cim.OfType("BusbarSection").Where(InService).Select(b => (Item: b, Node: NodeOf(b))).Where(b => b.Node >= 0).ToList();
        var infeeds = ReadInfeeds();
        FindVoltages(switches, lines, transformers);
        transformers = [.. transformers.Select(t => t with { Windings = [.. t.Windings.Select(w => w with { Kv = _nodeKv[w.End.Terminal] }).OrderByDescending(w => w.Kv)] })];
        (lines, transformers) = FuseRegulators(lines, transformers, switches, busbars.Select(b => b.Node).ToHashSet());

        bool Upper(int node) => _nodeKv[node] >= MediumKv;
        var upper = lines.Where(l => Upper(l.A.Terminal) && Upper(l.B.Terminal)).ToList();
        var ends = upper.SelectMany(l => new[] { l.A, l.B }).Concat(transformers.SelectMany(t => t.Windings).Where(w => w.Kv >= MediumKv).Select(w => w.End)).ToList();
        _reduced = new CimReduction(_nodes.Count, [.. switches.Where(s => Upper(s.A) && Upper(s.B))], ends, [.. busbars.Select(b => b.Node)],
            loads.Select(l => l.Node).Concat(solar.Select(s => s.Node)).Concat(shunts.Select(s => s.Node)).Concat(infeeds.Select(i => i.Node)), n => Container(cim[_nodes[n]])?.Type == "Bay");

        var feeding = transformers.Where(t => t.Windings[0].Kv >= HighKv && t.Windings.Any(w => w.Kv is >= MediumKv and < HighKv)).ToList();
        var stations = StationTransformers(transformers, switches, lines, loads, solar);
        return Rows(fallbackName, upper, feeding, [.. transformers.Except(feeding)], stations, loads, solar, infeeds, busbars, shunts);
    }

    private static string VersionName(string ns) =>
        ns.Contains("CIM100", StringComparison.OrdinalIgnoreCase) ? "CIM 100 (CIM 17, CGMES 3.0)"
        : ns.Split("cim", StringSplitOptions.None) is { Length: > 1 } parts && parts[^1].TrimEnd('#', '/') is { Length: > 0 and < 4 } number ? $"CIM {number}" : "CIM";

    // ---- consumption -------------------------------------------------------------------------

    private bool _momentary;

    private List<Load> ReadLoads()
    {
        var flows = cim.OfType("SvPowerFlow").Where(f => f.Text("SvPowerFlow.Terminal") is not null).ToLookup(f => f.Text("SvPowerFlow.Terminal")!);
        var points = cim.OfType("UsagePoint").SelectMany(p => p.All("UsagePoint.Equipments")).CountBy(e => e).ToDictionary();
        var list = new List<Load>();
        foreach (var c in cim.OfTypes("EnergyConsumer", "ConformLoad", "NonConformLoad"))
        {
            if (!InService(c) || NodeOf(c) is not (>= 0 and var node)) continue;
            var flow = flows[Terminals(c)[0].Id].FirstOrDefault();
            _momentary |= c.Text("EnergyConsumer.p") is not null || (c.Text("EnergyConsumer.pfixed") is null && flow is not null);
            list.Add(new(c, node, (c.Number("EnergyConsumer.p", "EnergyConsumer.pfixed") ?? flow?.Number("SvPowerFlow.p")) * _kw,
                (c.Number("EnergyConsumer.q", "EnergyConsumer.qfixed") ?? flow?.Number("SvPowerFlow.q")) * _kw,
                c.Number("EnergyConsumer.customerCount") is { } n ? (int)n : points.TryGetValue(c.Id, out var count) ? count : null,
                ProfileOf(cim[c.Text("ConformLoad.LoadGroup", "NonConformLoad.LoadGroup")]?.Name)));
        }
        if (_momentary && _own is null)
            Warn(L("Potrošnja"), L("Vršna snaga stanica uzeta je iz potrošnje u datoteci. U CIM-u je to obično potrošnja u jednom trenutku, pa proveri da li odgovara vrhu."));
        return list;
    }

    private static LoadProfile ProfileOf(string? group) => CimNames.Profiles.FirstOrDefault(p => group is not null && Workbooks.Key(p.Name) == Workbooks.Key(group)).Value;

    private List<Solar> ReadSolar()
    {
        var list = new List<Solar>();
        var units = cim.OfType("PhotoVoltaicUnit").ToDictionary(u => u.Id);
        var (other, otherKw) = (new List<CimObject>(), 0d);
        foreach (var c in cim.OfType("PowerElectronicsConnection"))
        {
            if (!InService(c) || NodeOf(c) is not (>= 0 and var node)) continue;
            var unit = c.All("PowerElectronicsConnection.PowerElectronicsUnit").Select(units.GetValueOrDefault).OfType<CimObject>()
                .Concat(units.Values.Where(u => u.Text("PowerElectronicsUnit.PowerElectronicsConnection") == c.Id)).FirstOrDefault();
            var rated = c.Number("PowerElectronicsConnection.ratedS") * _mva * 1000;
            if (unit is null) { other.Add(c); otherKw += rated ?? 0; continue; }
            if ((unit.Number("PowerElectronicsUnit.maxP") * _kw ?? rated) is { } kwp)
                list.Add(new(c, c.Name ?? unit.Name, node, kwp, rated < kwp ? rated : null, c.Flag("Equipment.aggregate")));
        }
        foreach (var m in cim.OfTypes("SynchronousMachine", "AsynchronousMachine"))
        {
            if (!InService(m) || NodeOf(m) is not (>= 0 and var node)) continue;
            var unit = cim[m.Text("RotatingMachine.GeneratingUnit")];
            var kw = unit?.Number("GeneratingUnit.maxOperatingP") * _kw;
            if (unit?.Type == "SolarGeneratingUnit" && kw is { } power) list.Add(new(m, unit.Name ?? m.Name, node, power, null, null));
            else { other.Add(m); otherKw += kw ?? m.Number("RotatingMachine.ratedS") * _mva * 1000 ?? 0; }
        }
        // A negative source is what some tools make of a generator of an unknown kind.
        foreach (var s in cim.OfType("EnergySource").Where(s => s.Number("EnergySource.activePower") < 0)) { other.Add(s); otherKw -= s.Number("EnergySource.activePower")!.Value * _kw; }
        if (other.Count > 0)
            Warn(L("Elektrane"), L($"Uvoze se samo solarne elektrane. Druge mašine i izvori nepoznate vrste nisu uvezeni: {List(other)}. Ukupno {otherKw:N0} kW."));
        return list;
    }

    /// <summary>Capacitor banks. One with more sections, or with a regulating control, can be switched; it is taken as one bank.</summary>
    private List<Shunt> ReadShunts()
    {
        var list = new List<Shunt>();
        var (reactors, other) = (new List<CimObject>(), new List<CimObject>());
        foreach (var c in cim.OfTypes("LinearShuntCompensator", "NonlinearShuntCompensator"))
        {
            if (!InService(c) || NodeOf(c) is not (>= 0 and var node)) continue;
            if (c.Type != "LinearShuntCompensator") { other.Add(c); continue; }
            var sections = c.Number("ShuntCompensator.maximumSections") is { } most and >= 1 ? most : 1;
            var kv = c.Number("ShuntCompensator.nomU") is { } u and > 0 ? (u >= 1500 ? u / 1000 : u) : (double?)null;
            if (c.Number("LinearShuntCompensator.bPerSection") is not { } b || kv is null) { other.Add(c); continue; }
            var kvar = b * kv.Value * kv.Value * sections * 1000;
            if (kvar <= 0) { reactors.Add(c); continue; }
            list.Add(new(c, c.Name, node, kvar, sections > 1 || c.Text("RegulatingCondEq.RegulatingControl") is not null));
        }
        if (reactors.Count > 0) Warn(L("Kondenzatori"), L($"Prigušnice nisu uvezene: {List(reactors)}."));
        if (other.Count > 0) Warn(L("Kondenzatori"), L($"Baterije bez nazivnog napona ili susceptanse, ili sa nelinearnim stepenima, nisu uvezene: {List(other)}."));
        return list;
    }

    private List<(CimObject Item, int Node)> ReadInfeeds()
    {
        var list = cim.OfTypes("ExternalNetworkInjection").ToList();
        if (list.Count == 0) list = [.. cim.OfTypes("EquivalentInjection", "EnergySource").Where(s => s.Number("EnergySource.activePower") is not < 0)];
        return [.. list.Where(InService).Select(i => (i, NodeOf(i))).Where(i => i.Item2 >= 0)];
    }

    /// <summary>What every medium-voltage busbar supplies through its 10/0.4 kV transformers, followed through the low-voltage network.</summary>
    private Dictionary<int, (List<Load> Loads, List<Solar> Solar)> StationTransformers(List<Transformer> transformers, List<CimSwitch> switches, List<Line> lines,
        List<Load> loads, List<Solar> solar)
    {
        var result = new Dictionary<int, (List<Load> Loads, List<Solar> Solar)>();
        var next = new Dictionary<int, List<int>>();
        void Join(int a, int b)
        {
            if (_nodeKv[a] >= MediumKv || _nodeKv[b] >= MediumKv) return;
            foreach (var (x, y) in new[] { (a, b), (b, a) }) if (next.TryGetValue(x, out var list)) list.Add(y); else next.Add(x, [y]);
        }
        foreach (var s in switches.Where(s => s.Closed)) Join(s.A, s.B);
        foreach (var l in lines.Where(l => l.A.Connected && l.B.Connected)) Join(l.A.Terminal, l.B.Terminal);
        var (loadsAt, solarAt) = (loads.ToLookup(l => l.Node), solar.ToLookup(s => s.Node));
        var (seen, shared, open) = (new HashSet<int>(), new List<CimObject>(), new List<CimObject>());

        foreach (var t in transformers)
        {
            if (t.Windings[0] is not { Kv: >= MediumKv and < HighKv } high) continue;
            if (high.End.Chain is { Closed: false } || !high.End.Connected || _reduced.CutOff.Contains(high.End.Terminal)) { open.Add(t.Item); continue; }
            var bus = _reduced.Bus(high.End.Node);
            if (!result.TryGetValue(bus, out var station)) result.Add(bus, station = ([], []));
            foreach (var low in t.Windings.Where(w => w.Kv < MediumKv))
            {
                if (seen.Contains(low.End.Terminal)) { shared.Add(t.Item); continue; }
                var stack = new Stack<int>([low.End.Terminal]);
                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (!seen.Add(node)) continue;
                    station.Loads.AddRange(loadsAt[node]);
                    station.Solar.AddRange(solarAt[node]);
                    foreach (var n in next.GetValueOrDefault(node) ?? []) stack.Push(n);
                }
            }
        }
        if (open.Count > 0) Warn(L("Stanice"), L($"Transformatori koji su u osnovnom stanju isključeni nisu uračunati: {List(open)}."));
        if (shared.Count > 0) Warn(L("Stanice"), L($"Transformatori čija je niskonaponska mreža spojena sa drugim transformatorom: {List(shared)}. Potrošnja te mreže je upisana samo jednoj stanici."));
        foreach (var t in transformers.Where(t => t.Windings.Count(w => w.Kv is >= MediumKv and < HighKv) > 1 && t.Windings[0].Kv < HighKv))
            Warn(L("Stanice"), L($"Transformator {Label(t.Item)} povezuje dve mreže srednjeg napona ({string.Join(" i ", t.Windings.Select(w => $"{w.Kv:0.###}"))} kV). To nije podržano, pa deo iza njega ostaje bez napajanja. Ako je to regulator napona na vodu, uvezi mrežu bez njega i upiši ga na Excel listu „Regulatori napona“."));
        return result;
    }

    private static string Number(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
}

/// <summary>Names that this application writes into a CIM file and recognises in one.</summary>
internal static class CimNames
{
    public static readonly (string Name, LoadProfile Value)[] Profiles =
        [("Domaćinstva", LoadProfile.Residential), ("Poslovni", LoadProfile.Commercial), ("Industrija", LoadProfile.Industrial)];
}
