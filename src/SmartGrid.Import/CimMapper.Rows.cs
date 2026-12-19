using SmartGrid.Core;

namespace SmartGrid.Import;

internal sealed partial class CimMapper
{
    private static readonly SectionEnd Plain = new(null, SwitchKind.Fixed, false, true);

    private CimReduction _reduced = null!;
    private HashSet<string> _remote = [];
    private readonly Dictionary<string, string> _switchNames = [];
    private readonly HashSet<CimObject> _weak = [];
    private readonly List<CimChain> _several = [];

    private sealed record Source(Transformer Item, Winding High, Winding Low, int Bus);

    private NetworkFile? Rows(string fallbackName, List<Line> lines, List<Transformer> feeding, List<Transformer> others,
        Dictionary<int, (List<Load> Loads, List<Solar> Solar)> behind, List<Load> loads, List<Solar> solar,
        List<(CimObject Item, int Node)> infeeds, List<(CimObject Item, int Node)> busbars, List<Shunt> shunts)
    {
        _remote = [.. cim.Objects.Select(o => o.Text("Control.PowerSystemResource")).OfType<string>()];
        bool High(int node) => _nodeKv[node] >= HighKv;

        // Sources first: every transformer of a substation needs a busbar of its own.
        var couplers = _reduced.Couplers.Select(c => (A: _reduced.Bus(c.A), B: _reduced.Bus(c.B), Chain: c)).ToList();
        var sources = Sources(feeding, lines, couplers);
        if (sources.Count == 0)
        {
            Error(L("Napojne TS"), feeding.Count > 0 ? L("Nijedna napojna TS nije mogla da se uveze.")
                : L("Nema transformatora koji napaja srednji napon (jedna strana od 30 kV naviše, druga od 1 do 30 kV). Datoteka sa samo jednim izvodom ne sadrži dovoljno podataka."));
            return null;
        }
        var isSource = sources.Select(s => s.Bus).ToHashSet();
        int Bus(int node) => isSource.Contains(node) ? node : _reduced.Bus(node);

        var supplyTransformers = others.Where(t => t.Windings.Count == 2 && t.Windings.All(w => w.Kv >= HighKv)).ToList();
        foreach (var t in others.Where(t => t.Windings.Count > 2 && t.Windings.Count(w => w.Kv >= HighKv) > 1))
            Warn(L("VN transformatori"), L($"Transformator {Label(t.Item)} ima više od dva namotaja, pa nije uvezen."));
        if (others.Where(t => t.Windings.Count(w => w.Kv >= HighKv) == 1).Select(t => t.Item).ToList() is { Count: > 0 } own)
            Warn(L("VN transformatori"), L($"Transformatori sa visokog napona pravo na niski nisu uvezeni: {List(own)}."));
        var highLines = lines.Where(l => High(l.A.Terminal)).ToList();
        var highInfeeds = infeeds.Where(i => High(i.Node)).ToList();

        // Busbars in the order in which they are met, so that the same file always gives the same names.
        var (medium, high) = (new List<int>(isSource), new List<int>());
        var met = new HashSet<int>(isSource);
        foreach (var bus in lines.SelectMany(l => new[] { l.A.Node, l.B.Node }).Concat(couplers.SelectMany(c => new[] { c.A, c.B })).Concat(behind.Keys)
            .Concat(supplyTransformers.SelectMany(t => t.Windings).Select(w => w.End.Node)).Concat(sources.Select(s => s.High.End.Node))
            .Concat(highInfeeds.Select(i => i.Node)).Select(Bus))
            if (met.Add(bus)) (High(bus) ? high : medium).Add(bus);
        var names = NameBusbars(medium, high, busbars, sources.Where(s => s.Bus != _reduced.Bus(s.Low.End.Node)).ToDictionary(s => s.Bus, s => s.Item.Item));
        string Id(int node) => names[Bus(node)].Id;
        NameSwitches();

        var nominal = sources.CountBy(s => _nodeKv[s.Bus]).MaxBy(x => x.Value).Key;
        double? Own(double kv) => kv != nominal ? kv : null;

        // What is connected straight to the medium voltage, and what is behind the transformers of the station.
        var lost = new List<CimObject>();
        var loadsAt = behind.ToDictionary(b => b.Key, b => b.Value.Loads);
        var solarAt = behind.ToDictionary(b => b.Key, b => b.Value.Solar);
        foreach (var l in loads.Where(l => _nodeKv[l.Node] >= MediumKv)) Place(loadsAt, l.Node, l, l.Item);
        foreach (var s in solar.Where(s => _nodeKv[s.Node] >= MediumKv)) Place(solarAt, s.Node, s, s.Item);
        void Place<T>(Dictionary<int, List<T>> at, int node, T value, CimObject item)
        {
            var bus = Bus(node);
            if (High(node) || _reduced.CutOff.Contains(node) || !met.Contains(bus)) lost.Add(item);
            else if (at.TryGetValue(bus, out var list)) list.Add(value);
            else at.Add(bus, [value]);
        }
        if (lost.Count > 0) Warn(L("Potrošnja"), L($"Nisu uvezeni potrošači i elektrane na visokom naponu, isključeni ili nepovezani: {List(lost)}."));

        var places = Positions(lines, busbars);
        var without = medium.Count(b => !places.ContainsKey(b));
        if (without > 0 && places.Count > 0) Warn(L("Šema"), L($"Koordinate nema {without} od {medium.Count} stanica, pa se šema crta automatski."));
        (double? X, double? Y) At(int bus) => without == 0 ? (places[bus].X, places[bus].Y) : (null, null);

        var plants = new List<PlantRow>();
        var stations = new List<StationRow>();
        var (withoutKw, withoutCustomers) = (0, 0);
        foreach (var bus in medium)
        {
            var roofs = 0d;
            foreach (var s in solarAt.GetValueOrDefault(bus) ?? [])
                if ((s.Aggregate ?? s.Kwp < NamedPlantKw) && !isSource.Contains(bus)) roofs += s.Kwp;
                else plants.Add(new(plants.Count + CimNetwork.FirstRow, s.Name ?? s.Item.Id, s.Item.Description, names[bus].Id, Math.Round(s.Kwp, 3), s.Kw is { } limit ? Math.Round(limit, 3) : null));
            if (isSource.Contains(bus)) continue;

            var mine = loadsAt.GetValueOrDefault(bus) ?? [];
            var consumes = mine.Count > 0 || behind.ContainsKey(bus);
            double? kw = !consumes ? 0 : mine.Count == 0 || mine.Any(l => l.Kw is null) ? null : mine.Sum(l => l.Kw!.Value);
            if (kw is null) withoutKw++;
            if (consumes && mine.All(l => l.Customers is null)) withoutCustomers++;
            var kvar = mine.Sum(l => l.Kvar ?? 0);
            stations.Add(new(stations.Count + CimNetwork.FirstRow, names[bus].Id, names[bus].Name, kw is { } p ? Math.Round(p, 3) : null,
                kw is > 0 && kvar != 0 ? Math.Round(kw.Value / Math.Sqrt(kw.Value * kw.Value + kvar * kvar), 4) : 0.95, mine.Sum(l => l.Customers ?? 0),
                mine.Count == 0 ? LoadProfile.Residential : mine.MaxBy(l => l.Kw ?? 0)!.Profile, Math.Round(roofs, 3), At(bus).X, At(bus).Y, Own(_nodeKv[bus])));
        }
        // Capacitor banks on medium voltage only: behind a station transformer they belong to the low voltage network.
        var capacitors = new List<CapacitorRow>();
        var capacitorIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notMedium = new List<CimObject>();
        foreach (var c in shunts)
        {
            var bus = Bus(c.Node);
            if (_nodeKv[c.Node] < MediumKv || High(c.Node) || _reduced.CutOff.Contains(c.Node) || !met.Contains(bus)) { notMedium.Add(c.Item); continue; }
            var id = c.Name is { Length: > 0 and <= NetworkBuilder.MaxPlantId } name && capacitorIds.Add(name) ? name : c.Item.Id;
            capacitorIds.Add(id);
            capacitors.Add(new(capacitors.Count + CimNetwork.FirstRow, id, names[bus].Id, Math.Round(c.Kvar, 1), c.Switched));
        }
        if (notMedium.Count > 0) Warn(L("Kondenzatori"), L($"Uvoze se samo baterije na srednjem naponu. Nisu uvezene: {List(notMedium)}."));

        if (isSource.SelectMany(b => loadsAt.GetValueOrDefault(b) ?? []).Select(l => l.Item).ToList() is { Count: > 0 } atSource)
            Warn(L("Potrošnja"), L($"Potrošači pravo na sabirnicama napojnih TS nisu uvezeni: {List(atSource)}."));
        if (withoutKw > 0) Warn(L("Stanice"), L($"Za {withoutKw} stanica datoteka nema potrošnju. Dopuni vršnu snagu u Excelu."));
        if (withoutCustomers > 0) Warn(L("Stanice"), L($"Za {withoutCustomers} stanica datoteka nema broj potrošača, pa je upisana 0. Bez njega FLISR ne zna koga prvo da napaja."));

        var (cables, sections, routes) = Sections([.. lines.Where(l => !High(l.A.Terminal))], Id, without == 0 ? node => places.GetValueOrDefault(_reduced.Bus(node)) : null);
        var couplerNames = new HashSet<string>();
        var couplerRows = couplers.Where(c => highInfeeds.Count > 0 || !High(c.A)).Select((c, i) => new CouplerRow(i + CimNetwork.FirstRow,
            Unique(_own is null ? _switchNames[c.Chain.Main.Item.Id] : Label(Container(c.Chain.Main.Item)!), couplerNames), Id(c.A), Id(c.B),
            c.Chain.Devices.Select(d => d.Item.Number("Switch.ratedCurrent")).OfType<double>().DefaultIfEmpty(0).Min() is > 0 and var amps ? amps : null,
            ApparatusOf(c.Chain, true))).ToList();

        var supply = highInfeeds.Count > 0 ? Supply(high, names, highLines, supplyTransformers, highInfeeds, Id, places, routes) : null;
        var strength = new Dictionary<int, double?>();
        if (supply is null)
        {
            if (highLines.Count + supplyTransformers.Count > 0)
                Warn(L("VN vodovi"), L("Mreža 110 i 35 kV nije uvezena, jer nema tačke napajanja iz prenosne mreže (ExternalNetworkInjection). Napojne TS su uzete kao da uvek imaju napon."));
        }
        else if (supply.Lines.Count == 0 && supply.Transformers.Count == 0 && sources.All(s => s.High.End is { Chain: null, Connected: true }) && high.Count == sources.Count && supply.Infeeds.Count == high.Count
            && sources.All(s => supply.Infeeds.Any(i => i.Bus == Id(s.High.End.Node))) && sources.Select(s => Id(s.High.End.Node)).Distinct().Count() == sources.Count)
        {
            // Only a source behind every transformer: that is what a substation without a supply network is.
            strength = sources.ToDictionary(s => s.Bus, s => supply.Infeeds.First(i => i.Bus == Id(s.High.End.Node)).ShortCircuitMva);
            supply = null;
        }

        // Two transformers of one substation would otherwise have the same name everywhere on the screen.
        var several = sources.Select(s => names[s.Bus].Name).OfType<string>().CountBy(n => n).Where(n => n.Value > 1).Select(n => n.Key).ToHashSet();
        string? SourceName(Source s) => names[s.Bus].Name is { } name && several.Contains(name) ? $"{name}, {Label(s.Item.Item)}" : names[s.Bus].Name;
        var sourceRows = sources.Select((s, i) => new SourceRow(i + CimNetwork.FirstRow, names[s.Bus].Id, SourceName(s), RatedMva(s.High, s.Low), Uk(s.High, s.Low),
            At(s.Bus).X, At(s.Bus).Y, Own(_nodeKv[s.Bus]), supply is null ? null : Id(s.High.End.Node),
            supply is null ? null : ApparatusOf(s.High.End.Chain, s.High.End.Connected), strength.GetValueOrDefault(s.Bus))).ToList();

        Report();
        Facts.Add(supply is null ? L($"Napojnih transformatora: {sourceRows.Count}, stanica i čvorišta: {stations.Count:N0}, deonica: {sections.Count:N0}, spojnih polja: {couplerRows.Count}.")
            : L($"Napojnih transformatora: {sourceRows.Count}, stanica i čvorišta: {stations.Count:N0}, deonica: {sections.Count:N0}, spojnih polja: {couplerRows.Count}, sabirnica 110 i 35 kV: {supply.Buses.Count}."));
        var protections = Protections();
        var region = cim.OfType("SubGeographicalRegion").ToList() is [var only] && Readable(only.Name) ? only.Name : null;
        return new NetworkFile(_own?.Text("Model.description") ?? region ?? fallbackName, nominal, without == 0 ? DiagramKind.Geographic : DiagramKind.Automatic, sourceRows, stations, cables, sections,
            couplerRows.Count > 0 ? couplerRows : null, supply, null, plants.Count > 0 ? plants : null, protections.Count > 0 ? protections : null,
            routes.Count > 0 ? routes : null) { Capacitors = capacitors.Count > 0 ? capacitors : null, Regulators = RegulatorRows() };
    }

    private readonly Dictionary<string, string> _sectionOf = [];

    private List<RegulatorRow>? RegulatorRows()
    {
        var used = new HashSet<string>();
        var rows = new List<RegulatorRow>();
        foreach (var (line, item, target, range, steps) in _regulators)
        {
            if (!_sectionOf.TryGetValue(line.Id, out var section)) continue;
            if (rows.Any(r => r.Section == section)) { Warn(L("Regulatori napona"), L($"Deonica {section} ima više regulatora; uvezen je samo prvi.")); continue; }
            rows.Add(new(rows.Count + CimNetwork.FirstRow, Unique(Readable(item.Name) ? item.Name! : $"REG {section}", used), section, target ?? 100, range, steps));
        }
        if (rows.Count > 0) Facts.Add(L($"Regulatora napona na deonicama: {rows.Count}."));
        return rows.Count > 0 ? rows : null;
    }

    /// <summary>Settings of simple overcurrent protection with a fixed delay. Anything else is only counted.</summary>
    private List<ProtectionRow> Protections()
    {
        var (rows, seen, skipped) = (new List<ProtectionRow>(), new HashSet<string>(), new List<CimObject>());
        foreach (var relay in cim.OfType("CurrentRelay"))
        {
            var breakers = relay.All("ProtectionEquipment.ProtectedSwitches").Where(_operated.Contains).ToList();
            if (breakers.Count == 0) continue;
            if (relay.Flag("CurrentRelay.inverseTimeFlag") == true || relay.Number("CurrentRelay.currentLimit1") is null || relay.Number("CurrentRelay.timeDelay1") is null) { skipped.Add(relay); continue; }
            foreach (var id in breakers.Where(seen.Add))
                rows.Add(new(rows.Count + CimNetwork.FirstRow, _switchNames[id], relay.Number("CurrentRelay.currentLimit1"), relay.Number("CurrentRelay.timeDelay1"),
                    relay.Number("CurrentRelay.currentLimit2"), relay.Number("CurrentRelay.timeDelay2"), cim[id]?.Number("ProtectedSwitch.breakingCapacity") / 1000));
        }
        if (skipped.Count > 0) Warn(L("Zaštita"), L($"Uvoze se samo prekostrujne zaštite sa stalnim vremenom. Nisu uvezene: {List(skipped)}."));
        return rows;
    }

    private List<Source> Sources(List<Transformer> feeding, List<Line> lines, List<(int A, int B, CimChain Chain)> couplers)
    {
        var sources = new List<Source>();
        var taken = new HashSet<int>();
        var withLines = lines.SelectMany(l => new[] { l.A, l.B }).Select(e => _reduced.Bus(e.Node)).ToHashSet();
        // The closed ones take the busbars, and a reserve one stays behind its open breaker.
        foreach (var t in feeding.OrderByDescending(t => t.Windings.All(w => w.End.Chain?.Closed ?? true)))
        {
            var used = t.Windings.Skip(1).Where(w => w.End.Chain is not null || withLines.Contains(_reduced.Bus(w.End.Node))).ToList();
            if (used.Count > 1)
            {
                Error(L("Napojne TS"), L($"Transformator {Label(t.Item)} ima tri povezana namotaja ({string.Join(", ", used.Prepend(t.Windings[0]).Select(w => $"{w.Kv:0.###}"))} kV). To još nije podržano."));
                continue;
            }
            var low = used.Count == 1 ? used[0] : t.Windings.First(w => w.Kv is >= MediumKv and < HighKv);
            if (low.Kv is < MediumKv or >= HighKv) { Warn(L("Napojne TS"), L($"Transformator {Label(t.Item)} nije povezan na srednji napon, pa nije uvezen.")); continue; }
            var bus = _reduced.Bus(low.End.Node);
            var chain = low.End.Chain;
            if (!low.End.Connected) { Warn(L("Napojne TS"), L($"Transformator {Label(t.Item)} nije povezan na strani srednjeg napona, pa nije uvezen.")); continue; }
            if (chain is not null && (!chain.Closed || taken.Contains(bus)))
            {
                couplers.Add((low.End.Terminal, bus, chain));
                bus = low.End.Terminal;
            }
            if (taken.Add(bus)) sources.Add(new(t, t.Windings[0], low, bus));
            else Error(L("Napojne TS"), L($"Transformator {Label(t.Item)} radi paralelno sa drugim na istoj sabirnici, a između njih nema aparata. Paralelan rad nije podržan."));
        }
        return sources;
    }

    private static string Unique(string name, HashSet<string> used)
    {
        var id = name;
        for (var i = 2; !used.Add(id); i++) id = $"{name} ({i})";
        return id;
    }

    /// <summary>Header of a file made by this application. Its names of busbars and couplers are known to be the right ones.</summary>
    private CimObject? _own;
    /// <summary>Breakers that are in the network, with their own settings.</summary>
    private readonly HashSet<string> _operated = [];

    private void Report()
    {
        if (!_nodeBreaker)
            Warn(L("Aparati"), L("Ovo je model za proračune, bez polja i aparata (čvorovi su TopologicalNode). Za upravljanje je potreban izvoz sa aparatima (ConnectivityNode)."));
        else if (_remote.Count == 0)
            Warn(L("Aparati"), L("Datoteka ne kaže koji su aparati daljinski upravljani, pa su svi upisani kao ručni. Dopuni kolone „daljinski“ u Excelu."));
        if (_weak.Count > 0)
            Warn(L("Aparati"), L($"U CIM-u su rastavljači ili osigurači, koji ne smeju da prekidaju struju opterećenja: {List(_weak)}. Ova aplikacija bi ih predlagala za prebacivanje pod opterećenjem, sa ekipom. Proveri ih pre odobravanja."));
        if (_several.Count > 0)
            Warn(L("Aparati"), L($"Na {_several.Count} mesta ima više aparata u nizu, a u modelu je jedan. Predstavljaju ih: {List(_several.Select(c => c.Main.Item))}."));
        if (_reduced.SpareBusbar.Count > 0)
            Warn(L("Aparati"), L($"Isključeni aparati prema drugom sistemu sabirnica nisu u modelu: {List(_reduced.SpareBusbar.Select(s => s.Item))}."));
        if (_reduced.Dangling.Count > 0)
            Warn(L("Aparati"), L($"Aparati iza kojih nema ničega nisu u modelu: {List(_reduced.Dangling.Select(s => s.Item))}."));
        if (_reduced.Joined.Count > 0)
            Warn(L("Aparati"), L($"Aparati u samoj stanici, na primer ispred transformatora, nisu u modelu: {List(_reduced.Joined.Select(c => c.Main.Item))}."));
        if (_outOfService.Count > 0) Warn(L("Elementi"), L($"Van pogona, pa nisu uvezeni: {List(_outOfService)}."));
        if (cim.OfTypes("SeriesCompensator", "Cut", "Clamp").ToList() is { Count: > 0 } skipped)
            Warn(L("Elementi"), L($"Nisu podržani, pa mreža na tom mestu može da bude prekinuta: {List(skipped)}."));
    }

    // ---- names -------------------------------------------------------------------------------

    private static bool Readable(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && !Guid.TryParse(name.Trim('_'), out _) && !LooksLikeGuid(name);

    /// <summary>Names may have up to 32 characters, so some tools write a shortened identifier into them.</summary>
    private static bool LooksLikeGuid(string name) => name.Length >= 24 && name.Count(c => c == '-') >= 3 && name.All(c => char.IsAsciiHexDigit(c) || c is '-' or '_');

    /// <summary>A busbar takes the first name that nobody else has: of its substation, its own, or both together.</summary>
    private Dictionary<int, (string Id, string? Name, string? Station)> NameBusbars(List<int> medium, List<int> high, List<(CimObject Item, int Node)> busbars, Dictionary<int, CimObject> sources)
    {
        var members = Enumerable.Range(0, _nodes.Count).ToLookup(_reduced.Bus, n => cim[_nodes[n]]);
        var bars = busbars.ToLookup(b => _reduced.Bus(b.Node), b => b.Item);
        var candidates = new Dictionary<int, (List<string> Names, CimObject? Station)>();
        foreach (var (bus, isHigh) in medium.Select(b => (b, false)).Concat(high.Select(b => (b, true))))
        {
            var nodes = members[bus].Append(cim[_nodes[bus]]).OfType<CimObject>().Distinct().ToList();
            var station = bars[bus].Concat(nodes).Select(Substation).OfType<CimObject>().FirstOrDefault() ?? StationOfEquipment(bus);
            // Behind a transformer without a busbar there is nothing better to say than which transformer it is.
            var own = bars[bus].Append(sources.GetValueOrDefault(bus)).Concat(nodes).Select(b => b?.Name).FirstOrDefault(Readable);
            var place = Readable(station?.Name) ? station!.Name : null;
            var both = own is not null && place is not null ? $"{place}/{own}" : null;
            string?[] order = isHigh || _own is not null ? [own, both, place is null ? null : $"{place} {Number(_nodeKv[bus])} kV"] : [place, own, both];
            // Our own files describe a busbar, others say more about the substation.
            candidates[bus] = ([.. order.OfType<string>().Select(n => n.Trim()).Distinct()], station);
        }
        var count = candidates.Values.SelectMany(c => c.Names).CountBy(n => n).ToDictionary();
        var used = new HashSet<string>();
        return candidates.ToDictionary(c => c.Key, c =>
        {
            var (list, station) = c.Value;
            var id = Unique(list.FirstOrDefault(n => count[n] == 1) ?? list.LastOrDefault() ?? _nodes[c.Key], used);
            var place = Readable(station?.Name) ? station!.Name : null;
            return (id, _own is not null ? bars[c.Key].Select(b => b.Description).FirstOrDefault() : station?.Description ?? (place != id ? place : null), place);
        });
    }

    private ILookup<int, CimObject>? _equipmentAt;

    private CimObject? StationOfEquipment(int bus)
    {
        _equipmentAt ??= cim.OfType("Terminal").Where(t => Node(t) >= 0 && cim[t.Text("Terminal.ConductingEquipment")] is { Type: not "ACLineSegment" })
            .ToLookup(t => _reduced.Bus(Node(t)), t => cim[t.Text("Terminal.ConductingEquipment")]!);
        return _equipmentAt[bus].Select(Substation).OfType<CimObject>().FirstOrDefault();
    }

    private void NameSwitches()
    {
        var items = SwitchTypes.SelectMany(t => cim.OfTypes(t.Types)).ToList();
        var count = items.Where(i => i.Name is not null).CountBy(i => i.Name!).ToDictionary();
        var used = new HashSet<string>();
        foreach (var i in items)
        {
            var places = new[] { Substation(i)?.Name, Container(i)?.Name }.Where(Readable).Distinct().ToList();
            var name = !Readable(i.Name) ? i.Id : count[i.Name!] == 1 ? i.Name! : places.Count > 0 ? $"{string.Join('/', places)}/{i.Name}" : $"{i.Name} {i.Id}";
            _switchNames[i.Id] = Unique(name, used);
        }
    }

    private SectionEnd ApparatusOf(CimChain? chain, bool connected)
    {
        if (chain is null) return connected ? Plain : new(null, SwitchKind.LoadBreak, false, false);
        var main = chain.Main;
        // A link that is closed, like a fuse, is not something that a dispatcher switches.
        if (main.Kind == CimSwitchKind.Link && chain.Closed && connected) return Plain;
        if (chain.Devices.Count > 1) _several.Add(chain);
        if (main.Kind >= CimSwitchKind.Disconnector) _weak.Add(main.Item);
        if (main.Kind == CimSwitchKind.Breaker) _operated.Add(main.Item.Id);
        return new(_switchNames[main.Item.Id], main.Kind == CimSwitchKind.Breaker ? SwitchKind.CircuitBreaker : SwitchKind.LoadBreak,
            main.Kind < CimSwitchKind.Disconnector && _remote.Contains(main.Item.Id), chain.Closed && connected);
    }

    // ---- lines -------------------------------------------------------------------------------

    /// <param name="place">Place of the station of a node, null when not every station has one and routes cannot be drawn.</param>
    private (List<CableRow>, List<SectionRow>, List<RouteRow>) Sections(List<Line> lines, Func<int, string> id, Func<int, (double X, double Y)>? place)
    {
        var (cables, sections, routes) = (new List<CableRow>(), new List<SectionRow>(), new List<RouteRow>());
        var known = new Dictionary<(string? Name, double? R, double? X, double? Amps, double? ShortKa), string>();
        var (cableNames, lineNames) = (new HashSet<string>(), new HashSet<string>());
        var (closed, withoutLength) = (new List<CimObject>(), new List<CimObject>());
        var names = lines.Where(l => l.Item.Name is not null).CountBy(l => l.Item.Name!).ToDictionary();
        var feeders = FeederHeads();
        foreach (var l in lines)
        {
            var (from, to) = (id(l.A.Node), id(l.B.Node));
            if (from == to) { closed.Add(l.Item); continue; }
            var (r, x, _) = Impedance(l.Item);
            if (l.Item.Number("Conductor.length") * _km is not (> 0 and var km))
            {
                // The calculation needs only the total, so any length gives the right result.
                withoutLength.Add(l.Item);
                km = 1;
            }
            double? Per(double? total) => total is { } t ? Math.Round(t / km, 5) : null;
            var key = (DataSheet(l.Item)?.Name, Per(r), Per(x), AmpacityOf(l.Item), ShortTimeOf(l.Item));
            if (!known.TryGetValue(key, out var cable))
            {
                cable = Unique(key.Name ?? $"{Text(key.Item2)}/{Text(key.Item3)} Ω/km, {Text(key.Item4)} A", cableNames);
                known.Add(key, cable);
                cables.Add(new(cables.Count + CimNetwork.FirstRow, cable, key.Item2, key.Item3, key.Item4, key.Item5));
            }
            var container = Container(l.Item)?.Name;
            var name = !Readable(l.Item.Name) ? $"{from}-{to}" : names[l.Item.Name!] == 1 ? l.Item.Name! : Readable(container) ? $"{container}/{l.Item.Name}" : $"{l.Item.Name} {from}-{to}";
            var feeder = new[] { l.A.Chain, l.B.Chain }.OfType<CimChain>().SelectMany(c => c.Devices).Select(d => d.Item.Id).Prepend(l.Item.Id)
                .Select(feeders.GetValueOrDefault).FirstOrDefault(f => f is not null);
            sections.Add(new(sections.Count + CimNetwork.FirstRow, Unique(name, lineNames), from, to, Math.Round(km, 4), cable, feeder,
                ApparatusOf(l.A.Chain, l.A.Connected), ApparatusOf(l.B.Chain, l.B.Connected)));
            _sectionOf[l.Item.Id] = sections[^1].Id!;
            // The first and the last point are the stations at the ends.
            if (place is not null && PathOf(l.Item) is { Count: > 2 } path)
            {
                // Points are in the order of the terminals, which is not always the order of the sections.
                double Far((double X, double Y) a, (double X, double Y) b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);
                if (Far(path[0], place(l.A.Node)) > Far(path[0], place(l.B.Node))) path.Reverse();
                for (var i = 1; i < path.Count - 1; i++) routes.Add(new(routes.Count + CimNetwork.FirstRow, sections[^1].Id, i, path[i].X, path[i].Y));
            }
        }
        if (closed.Count > 0) Warn(L("Deonice"), L($"Počinju i završavaju se na istoj sabirnici, pa nisu uvezene: {List(closed)}."));
        if (withoutLength.Count > 0) Warn(L("Deonice"), L($"Bez dužine su: {List(withoutLength)}. Upisan je 1 km sa ukupnim otporom deonice, pa je proračun tačan, a dužina nije."));
        return (cables, sections, routes);

        static string Text(double? v) => v is { } n ? Number(n) : "?";
    }

    /// <summary>In CIM 17 a feeder is an object, and it tells at which equipment it begins.</summary>
    private Dictionary<string, string> FeederHeads()
    {
        var heads = new Dictionary<string, string>();
        void Add(CimObject? feeder, CimObject? terminal)
        {
            if (feeder is not null && Readable(feeder.Name) && terminal?.Text("Terminal.ConductingEquipment") is { } equipment) heads.TryAdd(equipment, feeder.Name!);
        }
        foreach (var f in cim.OfType("Feeder")) foreach (var t in f.All("Feeder.NormalHeadTerminal")) Add(f, cim[t]);
        foreach (var t in cim.OfType("Terminal")) Add(cim[t.Text("Terminal.NormalHeadFeeder")], t);
        return heads;
    }

    /// <summary>Total resistance and reactance in ohms, and susceptance in siemens.</summary>
    private (double? R, double? X, double B) Impedance(CimObject line)
    {
        var per = cim[line.Text("ACLineSegment.PerLengthImpedance", "ACLineSegment.SequenceImpedance")];
        var length = line.Number("Conductor.length") * _km * (_perMetre ? 1000 : 1);
        return (line.Number("ACLineSegment.r") ?? per?.Number("PerLengthSequenceImpedance.r") * length,
            line.Number("ACLineSegment.x") ?? per?.Number("PerLengthSequenceImpedance.x") * length,
            line.Number("ACLineSegment.bch") ?? per?.Number("PerLengthSequenceImpedance.bch") * length ?? 0);
    }

    private ILookup<string, CimObject>? _assets;

    private CimObject? DataSheet(CimObject line)
    {
        _assets ??= cim.Objects.Where(o => o.Text("Asset.AssetInfo") is not null).SelectMany(a => a.All("Asset.PowerSystemResources").Select(r => (r, a))).ToLookup(x => x.r, x => x.a);
        var sheet = cim[line.Text("PowerSystemResource.AssetDatasheet")] ?? _assets[line.Id].Select(a => cim[a.Text("Asset.AssetInfo")]).FirstOrDefault(i => i is not null)
            ?? cim[line.Text("ACLineSegment.PerLengthImpedance", "ACLineSegment.SequenceImpedance")];
        return Readable(sheet?.Name) ? sheet : null;
    }

    private ILookup<string, (CimObject Limit, int Rank, bool OneSecond)>? _limits;

    /// <summary>The current that a line may carry without a time limit. Limits for a few minutes are not used.</summary>
    private double? AmpacityOf(CimObject line)
    {
        var limit = LimitsOf(line).Where(l => l.Rank < 2).Select(l => (l.Rank, Amps: l.Limit.Number("CurrentLimit.normalValue", "CurrentLimit.value"))).Where(l => l.Amps > 0)
            .OrderBy(l => l.Rank).ThenBy(l => l.Amps).FirstOrDefault().Amps;
        return (limit ?? DataSheet(line)?.Number("WireInfo.ratedCurrent")) is > 0 and var amps ? Math.Round(amps, 2) : null;
    }

    /// <summary>A limit for one second is what the cable withstands during a short circuit.</summary>
    private double? ShortTimeOf(CimObject line) =>
        LimitsOf(line).Where(l => l.OneSecond).Min(l => l.Limit.Number("CurrentLimit.normalValue", "CurrentLimit.value")) is > 0 and var amps ? Math.Round(amps / 1000, 3) : null;

    private IEnumerable<(CimObject Limit, int Rank, bool OneSecond)> LimitsOf(CimObject line)
    {
        _limits ??= cim.OfType("CurrentLimit").Select(l =>
        {
            var type = cim[l.Text("OperationalLimit.OperationalLimitType")];
            var kind = (type?.Text("OperationalLimitType.limitType", "OperationalLimitType.kind") ?? type?.Name ?? l.Name ?? "").ToLowerInvariant();
            var rank = type?.Flag("OperationalLimitType.isInfiniteDuration") == true || kind is "patl" or "normal" || kind.EndsWith(".patl") ? 0
                : type?.Flag("OperationalLimitType.isInfiniteDuration") == false || kind.Contains("patlt") || kind.Contains("tatl") || kind.EndsWith("tc") || kind.Contains("alarm") || kind.Contains("warning") ? 2 : 1;
            var set = cim[l.Text("OperationalLimit.OperationalLimitSet")];
            return (Equipment: set?.Text("OperationalLimitSet.Equipment") ?? cim[set?.Text("OperationalLimitSet.Terminal")]?.Text("Terminal.ConductingEquipment") ?? "", Limit: (l, rank, type?.Number("OperationalLimitType.acceptableDuration") == 1));
        }).ToLookup(x => x.Equipment, x => x.Limit);
        return _limits[line.Id];
    }

    // ---- transformers and the supply network -------------------------------------------------

    private double? RatedMva(Winding a, Winding b) =>
        new[] { a.Item.Number("PowerTransformerEnd.ratedS"), b.Item.Number("PowerTransformerEnd.ratedS") }.Where(s => s > 0).Min() is { } s ? Math.Round(s * _mva, 4) : null;

    /// <summary>Short-circuit voltage from the impedances, which may be written at either winding or between the two.</summary>
    private double? Uk(Winding a, Winding b)
    {
        if (RatedMva(a, b) is not { } mva) return null;
        double PerUnit(Winding w, double? ohms) => (ohms ?? 0) * mva / Math.Pow(w.Item.Number("PowerTransformerEnd.ratedU") * _ratedKv ?? w.Kv, 2);
        var (r, x) = (0d, 0d);
        foreach (var w in new[] { a, b })
        {
            var star = cim[w.Item.Text("TransformerEnd.StarImpedance")] ?? cim.OfType("TransformerStarImpedance").FirstOrDefault(i => i.All("TransformerStarImpedance.TransformerEnd").Contains(w.Item.Id));
            r += PerUnit(w, w.Item.Number("PowerTransformerEnd.r") ?? star?.Number("TransformerStarImpedance.r"));
            x += PerUnit(w, w.Item.Number("PowerTransformerEnd.x") ?? star?.Number("TransformerStarImpedance.x"));
        }
        if (x == 0)
            foreach (var w in new[] { a, b })
                if (cim.OfType("TransformerMeshImpedance").FirstOrDefault(m => m.Text("TransformerMeshImpedance.FromTransformerEnd") == w.Item.Id) is { } mesh)
                    (r, x) = (PerUnit(w, mesh.Number("TransformerMeshImpedance.r")), PerUnit(w, mesh.Number("TransformerMeshImpedance.x")));
        return x == 0 ? null : Math.Round(Math.Sqrt(r * r + x * x) * 100, 3);
    }

    /// <summary>A target voltage in percent of the nominal one. A value far from it is in another unit or of another winding.</summary>
    private double? Percent(CimObject? control, double kv) =>
        control?.Number("RegulatingControl.targetValue") * _kv / kv * 100 is > 80 and < 120 and var percent ? Math.Round(percent, 3) : null;

    /// <param name="places">Of busbars, by <see cref="CimReduction.Bus"/>.</param>
    /// <param name="routes">Routes of lines are added to those of sections.</param>
    private SupplyFile Supply(List<int> buses, Dictionary<int, (string Id, string? Name, string? Station)> names, List<Line> lines, List<Transformer> transformers,
        List<(CimObject Item, int Node)> infeeds, Func<int, string> id, Dictionary<int, (double X, double Y)> places, List<RouteRow> routes)
    {
        var (used, closed) = (new HashSet<string>(), new List<CimObject>());
        var changers = cim.OfType("RatioTapChanger").ToLookup(c => c.Text("RatioTapChanger.TransformerEnd") ?? "");
        var lineRows = new List<SupplyLineRow>();
        foreach (var l in lines)
        {
            var (from, to) = (id(l.A.Node), id(l.B.Node));
            if (from == to) { closed.Add(l.Item); continue; }
            var (r, x, b) = Impedance(l.Item);
            lineRows.Add(new(lineRows.Count + CimNetwork.FirstRow, Unique(Readable(l.Item.Name) ? l.Item.Name! : $"{from}-{to}", used), from, to, Round(r), Round(x),
                Math.Round(b * 1e6, 4), AmpacityOf(l.Item), ApparatusOf(l.A.Chain, l.A.Connected), ApparatusOf(l.B.Chain, l.B.Connected)));
            if (PathOf(l.Item) is { Count: > 2 } path
                && places.TryGetValue(_reduced.Bus(l.A.Node), out var a) && places.TryGetValue(_reduced.Bus(l.B.Node), out var z))
            {
                double Far((double X, double Y) p, (double X, double Y) q) => Math.Abs(p.X - q.X) + Math.Abs(p.Y - q.Y);
                if (Far(path[0], a) > Far(path[0], z)) path.Reverse();
                for (var i = 1; i < path.Count - 1; i++) routes.Add(new(routes.Count + CimNetwork.FirstRow, lineRows[^1].Id, i, path[i].X, path[i].Y));
            }
        }
        static double? Round(double? ohms) => ohms is { } v ? Math.Round(v, 6) : null;
        if (closed.Count > 0) Warn(L("VN vodovi"), L($"Počinju i završavaju se na istoj sabirnici, pa nisu uvezeni: {List(closed)}."));

        var transformerRows = new List<SupplyTransformerRow>();
        foreach (var t in transformers)
        {
            var (high, low) = (t.Windings[0], t.Windings[1]);
            var changer = t.Windings.SelectMany(w => changers[w.Item.Id]).FirstOrDefault();
            transformerRows.Add(new(transformerRows.Count + CimNetwork.FirstRow, Unique(Label(t.Item), used), id(high.End.Node), id(low.End.Node), RatedMva(high, low), Uk(high, low),
                Math.Abs(changer?.Number("RatioTapChanger.stepVoltageIncrement") ?? 0),
                Math.Floor(((changer?.Number("TapChanger.highStep") ?? 0) - (changer?.Number("TapChanger.lowStep") ?? 0)) / 2), Percent(cim[changer?.Text("TapChanger.TapChangerControl")], low.Kv),
                ApparatusOf(high.End.Chain, high.End.Connected), ApparatusOf(low.End.Chain, low.End.Connected)));
        }

        var infeedRows = infeeds.Select((x, i) =>
        {
            var kv = _nodeKv[x.Node];
            double? mva = x.Item.Number("ExternalNetworkInjection.maxInitialSymShCCurrent") is > 0 and var amps ? Math.Sqrt(3) * kv * amps / 1000
                : x.Item.Number("EnergySource.x") is > 0 and var ohms ? kv * kv / ohms : null;
            return new InfeedRow(i + CimNetwork.FirstRow, Label(x.Item), x.Item.Description, id(x.Node), Percent(cim[x.Item.Text("RegulatingCondEq.RegulatingControl")], kv) ?? 100,
                mva is { } v ? Math.Round(v, 2) : null);
        }).ToList();
        (double?, double?) MapOf(int bus) => places.TryGetValue(_reduced.Bus(bus), out var p) ? (p.X, p.Y) : (null, null);
        return new([.. buses.Select((b, i) => new SupplyBusRow(i + CimNetwork.FirstRow, names[b].Id, _own is null ? null : names[b].Name, names[b].Station ?? names[b].Id, _nodeKv[b], null, null,
            MapOf(b).Item1, MapOf(b).Item2))], lineRows, transformerRows, infeedRows);
    }

    // ---- coordinates -------------------------------------------------------------------------

    private ILookup<string, CimObject>? _points;
    private ILookup<string, CimObject> Points => _points ??= cim.OfType("PositionPoint").ToLookup(p => p.Text("PositionPoint.Location") ?? "");
    private ILookup<string, string>? _locations;

    /// <summary>The points of the location of an item in their order: one for a place, more for the route of a line.</summary>
    private List<(double X, double Y)> PathOf(CimObject? item)
    {
        if (item is null || Points.Count == 0) return [];
        _locations ??= cim.OfTypes("Location", "ServiceLocation").SelectMany(l => l.All("Location.PowerSystemResources").Select(r => (Resource: r, l.Id))).ToLookup(x => x.Resource, x => x.Id);
        var found = _locations[item.Id].Append(item.Text("PowerSystemResource.Location") ?? "").Select(l => Points[l]).FirstOrDefault(p => p.Any()) ?? [];
        return [.. found.OrderBy(p => p.Number("PositionPoint.sequenceNumber") ?? 0).Select(p => (X: p.Number("PositionPoint.xPosition"), Y: p.Number("PositionPoint.yPosition")))
            .Where(p => p.X is not null && p.Y is not null).Select(p => (p.X!.Value, p.Y!.Value))];
    }

    /// <summary>Place of every busbar: of its substation, of equipment on it, or the end of a line that comes to it.</summary>
    private Dictionary<int, (double X, double Y)> Positions(List<Line> lines, List<(CimObject Item, int Node)> busbars)
    {
        var result = new Dictionary<int, (double X, double Y)>();
        if (Points.Count == 0) return result;
        var Of = PathOf;
        void Put(int node, CimObject? item)
        {
            if (node >= 0 && !result.ContainsKey(_reduced.Bus(node)) && Of(item) is [var p, ..]) result.Add(_reduced.Bus(node), p);
        }

        for (var n = 0; n < _nodes.Count; n++) Put(n, Substation(cim[_nodes[n]]));
        foreach (var b in busbars) { Put(b.Node, b.Item); Put(b.Node, Substation(b.Item)); }
        foreach (var t in cim.OfType("Terminal")) if (cim[t.Text("Terminal.ConductingEquipment")] is { Type: not "ACLineSegment" } e) Put(Node(t), e);
        foreach (var l in lines)
            if (Of(l.Item) is { Count: > 1 } path)
            {
                result.TryAdd(_reduced.Bus(l.A.Node), path[0]);
                result.TryAdd(_reduced.Bus(l.B.Node), path[^1]);
            }
        return result;
    }
}
