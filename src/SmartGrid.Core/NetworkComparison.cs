namespace SmartGrid.Core;

public enum ElementGroup { Network, Substation, Feeder, Station, Cable, Section, Switch, Supply, LowVoltage, Plant, Protection }

public enum ElementChangeKind { Added, Removed, Changed }

public sealed record FieldChange(string Name, string Old, string New);

/// <param name="Important">Changes what the dispatcher or a crew may rely on: a connection, a normal position, remote control, a limit.</param>
public sealed record ElementChange(ElementGroup Group, ElementChangeKind Kind, string Id, string Name, IReadOnlyList<FieldChange> Fields, bool Important);

/// <summary>A network in its normal state on the coldest winter day, so that two versions can be compared.</summary>
/// <param name="MaxLoading">Percent, null when the calculation has no solution.</param>
public sealed record NetworkFigures(int Substations, int Feeders, int Stations, int Sections, double LengthKm, int Switches, int Remote,
    int Customers, double PeakKw, double? MaxLoading, string MaxLoadingAt, double? MinVoltage, string MinVoltageAt)
{
    public static NetworkFigures Of(GridModel model, Topology topology)
    {
        var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15), TimeSpan.FromHours(24));
        var flow = model.Supply is { } supply
            ? SupplyFlow.SolveBoth(model, model.NormalState(), supply.NormalState(), loads, new int[model.Substations.Count], new int[supply.Elements.Count]).Flow
            : VoltageRegulator.SolveSettled(model, topology, loads, new int[model.Substations.Count]);
        var hottest = flow.Converged ? model.Branches.MaxBy(b => flow.LoadingPercent[b.Index]) : null;
        var lowest = flow.Converged ? model.Buses.Where(b => !double.IsNaN(flow.VoltagePu[b.Index]) && topology.IsLive(b.Index)).MinBy(b => flow.VoltagePu[b.Index]) : null;
        return new(model.Substations.Count, model.Feeders.Count, model.Buses.Count(b => !b.IsSource), model.Branches.Count(b => !b.Coupler),
            model.Branches.Sum(b => b.LengthKm), model.Switches.Count(s => s.IsOperable), model.Switches.Count(s => s.IsOperable && s.Remote),
            model.TotalCustomers, model.Buses.Sum(b => b.PeakKw),
            hottest is null ? null : flow.LoadingPercent[hottest.Index], hottest?.Id ?? "",
            lowest is null ? null : flow.VoltagePu[lowest.Index] * 100, lowest?.Id ?? "");
    }
}

/// <summary>What another version of the network would change. Elements are recognised by their identifier, the order of rows means nothing.</summary>
/// <param name="SameNetwork">False when most of the apparatus is unknown, so a list of differences would say nothing.</param>
/// <param name="Moved">Elements with nothing new except their place on the diagram.</param>
public sealed record NetworkComparison(bool SameNetwork, NetworkFigures Before, NetworkFigures After, IReadOnlyList<ElementChange> Changes, int Moved)
{
    /// <summary>Stands for all low-voltage feeders when one of the versions has none.</summary>
    public static string LowVoltageNetwork => L("Mreža 0,4 kV");

    public bool IsEmpty => Changes.Count == 0 && Moved == 0;

    public static string LowFeederId(LowFeeder f) => LowFeederId(f.Station, f.Id);
    public static string LowFeederId(string station, string feeder) => L($"{station}, izvod {feeder}");

    public static NetworkComparison Create(GridModel from, GridModel to)
    {
        var (before, after) = (Topology.Trace(from, from.NormalState()), Topology.Trace(to, to.NormalState()));
        var figures = (NetworkFigures.Of(from, before), NetworkFigures.Of(to, after));
        var known = from.Switches.Where(s => s.IsOperable).ToList();
        var ids = to.Switches.Where(s => s.IsOperable).Select(s => s.Id).ToHashSet();
        if (known.Count(s => ids.Contains(s.Id)) * 2 < known.Count) return new(false, figures.Item1, figures.Item2, [], 0);

        var list = new List<ElementChange>();
        var moved = 0;
        var network = Fields((L("Naziv"), from.Name, to.Name, false), (L("Napon (kV)"), N(from.NominalKv), N(to.NominalKv), true), (L("Crtanje šeme"), from.Diagram.Text(), to.Diagram.Text(), false));
        if (network.Fields.Count > 0) list.Add(new(ElementGroup.Network, ElementChangeKind.Changed, L("Mreža"), to.Name, network.Fields, network.Important));

        Compare(ElementGroup.Substation, from.Substations, to.Substations, s => from.Buses[s.Bus].Id, s => to.Buses[s.Bus].Id, s => s.Name, (a, b) =>
        [
            (L("Naziv"), a.Name, b.Name, false),
            (L("Snaga (MVA)"), N(a.RatedMva), N(b.RatedMva), true),
            (L("Uk (%)"), N(a.ShortCircuitPercent), N(b.ShortCircuitPercent), true),
            (L("Snaga kratkog spoja VN (MVA)"), Known(a.SupplyMva), Known(b.SupplyMva), false),
            (L("Napon (kV)"), N(from.Kv(a.Bus)), N(to.Kv(b.Bus)), true),
        ], (a, b) => Place(from.Buses[a.Bus], to.Buses[b.Bus]));

        Compare(ElementGroup.Feeder, from.Feeders, to.Feeders, f => f.Id, f => f.Id, f => f.Id, (a, b) =>
        [
            (L("Napojna TS"), from.Substations[a.Substation].Name, to.Substations[b.Substation].Name, true),
            (L("Prekidač"), from.Switches[a.HeadSwitch].Id, to.Switches[b.HeadSwitch].Id, true),
        ]);

        string SuppliedBy(GridModel model, Topology topology, int bus) =>
            topology.NodeFeeder[bus] is >= 0 and var feeder ? model.Feeders[feeder].Id : topology.NodeSubstation[bus] is >= 0 and var s ? model.Substations[s].Name : L("bez napajanja");
        Compare(ElementGroup.Station, from.Buses.Where(b => !b.IsSource), to.Buses.Where(b => !b.IsSource), b => b.Id, b => b.Id, b => b.Name, (a, b) =>
        [
            (L("Naziv"), a.Name, b.Name, false),
            (L("Napaja se sa izvoda"), SuppliedBy(from, before, a.Index), SuppliedBy(to, after, b.Index), true),
            (L("Napon (kV)"), N(from.Kv(a.Index)), N(to.Kv(b.Index)), true),
            (L("Vršna snaga (kW)"), N(a.PeakKw), N(b.PeakKw), false),
            (L("Faktor snage"), N(a.PowerFactor), N(b.PowerFactor), false),
            (L("Potrošača"), N(a.Customers), N(b.Customers), false),
            (L("Vrsta potrošnje"), a.Profile.Text(), b.Profile.Text(), false),
            (L("Solarna snaga (kWp)"), N(a.PvKwp), N(b.PvKwp), false),
        ], Place);

        Compare(ElementGroup.Plant, from.Plants, to.Plants, p => p.Id, p => p.Id, p => p.Name, (a, b) =>
        [
            (L("Naziv"), a.Name, b.Name, false),
            (L("Stanica"), from.Buses[a.Bus].Id, to.Buses[b.Bus].Id, true),
            (L("Instalisana snaga (kWp)"), N(a.Kwp), N(b.Kwp), false),
            (L("Odobrena snaga (kW)"), N(a.Kw), N(b.Kw), true),
        ]);

        Compare(ElementGroup.Protection, from.Protections, to.Protections, p => from.Switches[p.Switch].Id, p => to.Switches[p.Switch].Id, _ => "", (a, b) =>
        [
            (L("I> (A)"), N(a.PickupA), N(b.PickupA), true),
            (L("t> (s)"), N(a.TimeS), N(b.TimeS), true),
            (L("I>> (A)"), Known(a.HighA), Known(b.HighA), true),
            (L("t>> (s)"), a.HighA is null ? L("nema") : N(a.HighTimeS), b.HighA is null ? L("nema") : N(b.HighTimeS), true),
            (L("Moć prekidanja (kA)"), Known(a.BreakingKa), Known(b.BreakingKa), true),
        ]);

        // One corrected cable type may touch thousands of sections. It is named once, or it would hide everything else.
        var (oldCables, newCables) = (CableTypes(from), CableTypes(to));
        foreach (var (type, a) in oldCables)
        {
            if (!newCables.TryGetValue(type, out var b)) continue;
            var (changed, important) = Fields(
                (L("Dozvoljena struja (A)"), N(a.AmpacityA), N(b.AmpacityA), true), (L("R (Ω/km)"), N(a.ROhmPerKm), N(b.ROhmPerKm), false), (L("X (Ω/km)"), N(a.XOhmPerKm), N(b.XOhmPerKm), false),
                (L("Kratkotrajna struja 1 s (kA)"), Known(a.ShortTimeKa), Known(b.ShortTimeKa), false));
            if (changed.Count > 0) list.Add(new(ElementGroup.Cable, ElementChangeKind.Changed, type, L($"deonica sa ovim vodom: {to.Branches.Count(x => !x.Coupler && x.Cable.Name == type)}"), changed, important));
        }
        bool ByType(Branch a, Branch b) => a.Cable.Name == b.Cable.Name && oldCables.ContainsKey(a.Cable.Name) && newCables.ContainsKey(a.Cable.Name);
        Compare(ElementGroup.Section, from.Branches, to.Branches, b => b.Id, b => b.Id, _ => "", (a, b) =>
        [
            (L("Spaja"), Ends(from, a), Ends(to, b), true),
            (L("Dužina (km)"), N(a.LengthKm), N(b.LengthKm), false),
            (L("Vod"), a.Cable.Name, b.Cable.Name, false),
            .. ByType(a, b) ? Array.Empty<(string, string, string, bool)>() :
            [
                (L("Dozvoljena struja (A)"), N(a.Cable.AmpacityA), N(b.Cable.AmpacityA), true),
                (L("R (Ω/km)"), N(a.Cable.ROhmPerKm), N(b.Cable.ROhmPerKm), false),
                (L("X (Ω/km)"), N(a.Cable.XOhmPerKm), N(b.Cable.XOhmPerKm), false),
                (L("Kratkotrajna struja 1 s (kA)"), Known(a.Cable.ShortTimeKa), Known(b.Cable.ShortTimeKa), false),
            ],
        ], (a, b) => from.RouteOf(a.Index).SequenceEqual(to.RouteOf(b.Index)));

        // Apparatus of a new or a removed section goes with the section.
        var (oldSections, newSections) = (from.Branches.Select(b => b.Id).ToHashSet(), to.Branches.Select(b => b.Id).ToHashSet());
        Compare(ElementGroup.Switch,
            from.Switches.Where(s => newSections.Contains(from.Branches[s.Branch].Id)), to.Switches.Where(s => oldSections.Contains(to.Branches[s.Branch].Id)),
            s => s.Id, s => s.Id, _ => "", (a, b) =>
        [
            (L("Deonica"), from.Branches[a.Branch].Id, to.Branches[b.Branch].Id, true),
            (L("Vrsta"), a.Kind.Text(), b.Kind.Text(), true),
            (L("Osnovno stanje"), State(a.NormallyClosed), State(b.NormallyClosed), true),
            (L("Upravljanje"), a.Remote ? L("daljinsko") : L("ručno"), b.Remote ? L("daljinsko") : L("ručno"), true),
        ]);

        CompareSupply(from.Supply, to.Supply);
        CompareLowVoltage();
        return new(true, figures.Item1, figures.Item2, [.. list.OrderByDescending(c => c.Important).ThenByDescending(c => c.Kind == ElementChangeKind.Removed).ThenBy(c => c.Group).ThenBy(c => c.Kind)], moved);

        void CompareSupply(SupplyNetwork? a, SupplyNetwork? b)
        {
            if (a is null && b is null) return;
            Compare(ElementGroup.Supply, a?.Buses ?? [], b?.Buses ?? [], x => x.Id, x => x.Id, x => x.Name, (x, y) =>
            [
                (L("Naziv"), x.Name, y.Name, false), (L("Postrojenje"), x.Station, y.Station, false), (L("Napon (kV)"), N(x.Kv), N(y.Kv), true),
            ]);
            string Far(GridModel model, SupplyNetwork net, SupplyElement e) =>
                e.Kind == SupplyKind.Substation ? model.Buses[model.Substations[e.To].Bus].Id : net.Buses[e.To].Id;
            Compare(ElementGroup.Supply, a?.Elements ?? [], b?.Elements ?? [], x => x.Id, x => x.Id, x => x.Kind.Text(), (x, y) =>
            [
                (L("Vrsta"), x.Kind.Text(), y.Kind.Text(), true),
                (L("Spaja"), $"{a!.Buses[x.From].Id} – {Far(from, a, x)}", $"{b!.Buses[y.From].Id} – {Far(to, b, y)}", true),
                (L("R (Ω)"), N(x.ROhm), N(y.ROhm), false), (L("X (Ω)"), N(x.XOhm), N(y.XOhm), false), (L("B (µS)"), N(x.BMicroS), N(y.BMicroS), false),
                (L("Dozvoljena struja (A)"), N(x.RatedA), N(y.RatedA), true), (L("Snaga (MVA)"), N(x.RatedMva), N(y.RatedMva), true), (L("Uk (%)"), N(x.UkPercent), N(y.UkPercent), false),
                (L("Regulacija"), Taps(x), Taps(y), false),
            ]);
            var (oldElements, newElements) = ((a?.Elements ?? []).Select(e => e.Id).ToHashSet(), (b?.Elements ?? []).Select(e => e.Id).ToHashSet());
            // The switch of a transformer may carry the name of its element, which would otherwise look like one changed thing.
            Compare(ElementGroup.Supply, (a?.Switches ?? []).Where(s => newElements.Contains(a!.Elements[s.Element].Id)), (b?.Switches ?? []).Where(s => oldElements.Contains(b!.Elements[s.Element].Id)),
                s => s.Id, s => s.Id, _ => L("Aparat"), (x, y) =>
            [
                (L("Osnovno stanje"), State(x.NormallyClosed), State(y.NormallyClosed), true), (L("Upravljanje"), x.Remote ? L("daljinsko") : L("ručno"), y.Remote ? L("daljinsko") : L("ručno"), true),
                (L("Vrsta"), x.Kind.Text(), y.Kind.Text(), true),
            ]);
            Compare(ElementGroup.Supply, a?.Infeeds ?? [], b?.Infeeds ?? [], x => x.Id, x => x.Id, _ => L("Napajanje iz prenosne mreže"), (x, y) =>
            [
                (L("Sabirnica"), a!.Buses[x.Bus].Id, b!.Buses[y.Bus].Id, true), (L("Napon (%)"), N(x.VoltagePu * 100), N(y.VoltagePu * 100), true),
                (L("Snaga kratkog spoja (MVA)"), N(x.ShortCircuitMva), N(y.ShortCircuitMva), false),
            ]);
        }

        // Feeders of a new or a removed station go with the station. The whole low-voltage network is named once.
        void CompareLowVoltage()
        {
            if (from.LowFeeders.Count == 0 && to.LowFeeders.Count == 0) return;
            if (from.LowFeeders.Count == 0 || to.LowFeeders.Count == 0)
            {
                var (kind, all) = to.LowFeeders.Count == 0 ? (ElementChangeKind.Removed, from.LowFeeders) : (ElementChangeKind.Added, to.LowFeeders);
                list.Add(new(ElementGroup.LowVoltage, kind, LowVoltageNetwork, L($"izvoda: {all.Count}, stanica: {all.Select(f => f.Station).Distinct().Count()}"), [], kind == ElementChangeKind.Removed));
                return;
            }
            var (oldStations, newStations) = (from.Buses.Select(b => b.Id).ToHashSet(), to.Buses.Select(b => b.Id).ToHashSet());
            Compare(ElementGroup.LowVoltage, from.LowFeeders.Where(f => newStations.Contains(f.Station)), to.LowFeeders.Where(f => oldStations.Contains(f.Station)),
                LowFeederId, LowFeederId, f => f.Name, (a, b) =>
            [
                (L("Naziv"), a.Name, b.Name, false),
                (L("Osigurač (A)"), a.FuseA is { } x ? N(x) : "", b.FuseA is { } y ? N(y) : "", false),
            ]);
        }

        void Compare<T>(ElementGroup group, IEnumerable<T> old, IEnumerable<T> next, Func<T, string> oldId, Func<T, string> nextId, Func<T, string> name,
            Func<T, T, (string, string, string, bool)[]> fields, Func<T, T, bool>? place = null)
        {
            var left = old.ToDictionary(oldId);
            foreach (var b in next)
            {
                var id = nextId(b);
                if (!left.Remove(id, out var a)) { list.Add(new(group, ElementChangeKind.Added, id, name(b), [], false)); continue; }
                var (changed, important) = Fields(fields(a, b));
                if (changed.Count > 0) list.Add(new(group, ElementChangeKind.Changed, id, name(b), changed, important));
                else if (place is not null && !place(a, b)) moved++;
            }
            foreach (var (id, a) in left) list.Add(new(group, ElementChangeKind.Removed, id, name(a), [], true));
        }
    }

    /// <summary>Cable types whose name always means the same data in this model.</summary>
    private static Dictionary<string, CableType> CableTypes(GridModel model) => model.Branches.Where(b => !b.Coupler && b.Cable.Name != "").Select(b => b.Cable).Distinct()
        .GroupBy(c => c.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());

    private static bool Place(Bus a, Bus b) => Math.Abs(a.X - b.X) < 1e-9 && Math.Abs(a.Y - b.Y) < 1e-9 && a.MapX == b.MapX && a.MapY == b.MapY;

    private static (List<FieldChange> Fields, bool Important) Fields(params (string Name, string Old, string New, bool Important)[] all)
    {
        var changed = all.Where(f => f.Old != f.New).ToList();
        return ([.. changed.Select(f => new FieldChange(f.Name, f.Old, f.New))], changed.Any(f => f.Important));
    }

    /// <summary>A section may be written from either end.</summary>
    private static string Ends(GridModel model, Branch b) => string.Join(" – ", new[] { model.Buses[b.From].Id, model.Buses[b.To].Id }.Order(StringComparer.Ordinal));
    private static string Taps(SupplyElement e) => e.MaxTap == 0 && e.TargetPu == 0 ? L("nema") : L($"{e.MinTap} do {e.MaxTap} po {N(e.TapStepPercent)}%{(e.TargetPu > 0 ? L($", drži {N(e.TargetPu * 100)}%") : "")}");
    private static string State(bool closed) => closed ? L("uključen") : L("isključen");
    private static string N(double value) => value.ToString("0.######");
    private static string Known(double? value) => value is { } v and > 0 ? N(v) : L("nema");
}

public static class ComparisonLabels
{
    public static string Text(this ElementGroup group) => group switch
    {
        ElementGroup.Substation => L("Napojne TS"),
        ElementGroup.Feeder => L("Izvodi"),
        ElementGroup.Station => L("Stanice"),
        ElementGroup.Cable => L("Vrste vodova"),
        ElementGroup.Section => L("Deonice i spojna polja"),
        ElementGroup.Switch => L("Aparati"),
        ElementGroup.Supply => L("Mreža 110 i 35 kV"),
        ElementGroup.LowVoltage => L("Izvodi 0,4 kV"),
        ElementGroup.Plant => L("Elektrane"),
        ElementGroup.Protection => L("Zaštita"),
        _ => L("Mreža"),
    };

    public static string Text(this ElementChangeKind kind) => kind switch
    {
        ElementChangeKind.Added => L("Novo"),
        ElementChangeKind.Removed => L("Uklonjeno"),
        _ => L("Izmenjeno"),
    };

    internal static string Text(this DiagramKind kind) => kind switch { DiagramKind.Drawn => L("crtana"), DiagramKind.Geographic => L("geografska"), _ => L("automatska") };
    internal static string Text(this LoadProfile profile) => profile switch { LoadProfile.Commercial => L("poslovna"), LoadProfile.Industrial => L("industrijska"), _ => L("domaćinstva") };
    internal static string Text(this SwitchKind kind) => kind switch { SwitchKind.CircuitBreaker => L("prekidač"), SwitchKind.LoadBreak => L("rastavljač snage"), _ => L("bez aparata") };
    internal static string Text(this SupplyKind kind) => kind switch { SupplyKind.Line => L("vod"), SupplyKind.Transformer => L("transformator"), SupplyKind.Coupler => L("spojno polje"), _ => L("veza sa napojnom TS") };
}
