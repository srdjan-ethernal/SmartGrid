using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>Bus couplers, several medium voltages and the 110 and 35 kV network above the substations.</summary>
public static partial class NetworkBuilder
{
    internal const string CouplerSheet = "Spojna polja", BusSheet = "VN sabirnice", LineSheet = "VN vodovi",
        TransformerSheet = "VN transformatori", InfeedSheet = "Napajanje";
    private const double DefaultCouplerA = 1250;

    private delegate void RowError(string sheet, int row, string text);
    private delegate void NumberCheck(string sheet, int row, string column, double? value, double min, double max, double usualMin, double usualMax);
    private delegate void UniqueCheck(string sheet, string what, IEnumerable<(int Row, string? Id)> rows);

    /// <summary>Designations from the rows, also when the network cannot be made because of mistakes elsewhere.</summary>
    internal static KnownNames NamesIn(NetworkFile file)
    {
        static HashSet<string> Set(IEnumerable<string?> names) => new(names.OfType<string>(), StringComparer.OrdinalIgnoreCase);
        var ends = SwitchIds(file);
        var supply = file.Supply;
        var switches = file.Sections.SelectMany((s, i) => new[] { s.Start.Kind == SwitchKind.Fixed ? null : ends[i].Start, s.End.Kind == SwitchKind.Fixed ? null : ends[i].End })
            .Concat(MediumCouplers(file).Select(CouplerSwitchId)).Concat(SupplySwitchIds(file).Select(s => s.Id));
        var above = supply is null ? [] : supply.Lines.Select(LineId).Concat(supply.Transformers.Select(TransformerId)).Concat(SupplyCouplers(file).Select(CouplerId))
            .Concat(file.Sources.Where(s => s.SupplyBus is not null).Select(s => s.Id!)).ToList();
        return new(Set(file.Stations.Select(s => s.Id)), Set(file.Sources.Select(s => s.Id)), Set(switches), Set(file.Sections.Select(SectionId).Concat(above)),
            Set(Heads(file).Select(h => h.Feeder)), Set(above), Set(supply?.Buses.Select(b => b.Id) ?? []), Set((file.Plants ?? []).Select(p => p.Id)));
    }

    private static string CouplerId(CouplerRow c) => c.Id ?? $"{c.From}-{c.To}";
    private static string CouplerSwitchId(CouplerRow c) => c.End.Id ?? $"{c.From}/{c.To}";
    private static string LineId(SupplyLineRow l) => l.Id ?? $"{l.From}-{l.To}";
    private static string TransformerId(SupplyTransformerRow t) => t.Id ?? $"{t.High}-{t.Low}";
    private static string SupplySwitchId(SourceRow s) => s.SupplyEnd?.Id ?? $"{s.SupplyBus}/{s.Id}";

    private static HashSet<string> MediumIds(NetworkFile file) =>
        [.. file.Sources.Select(s => s.Id).Concat(file.Stations.Select(s => s.Id)).OfType<string>()];

    private static IEnumerable<CouplerRow> MediumCouplers(NetworkFile file)
    {
        var ids = MediumIds(file);
        return (file.Couplers ?? []).Where(c => c.From is not null && ids.Contains(c.From));
    }

    private static IEnumerable<CouplerRow> SupplyCouplers(NetworkFile file)
    {
        var ids = MediumIds(file);
        return (file.Couplers ?? []).Where(c => c.From is not null && !ids.Contains(c.From));
    }

    private static void CheckSupplyRows(NetworkFile file, List<ImportMessage> messages, RowError error, RowError missing,
        NumberCheck number, UniqueCheck unique, (string Start, string End)[] sectionSwitches)
    {
        var nominal = file.NominalKv ?? 10;
        foreach (var s in file.Sources) if (s.Kv is { } kv) number("Napojne TS", s.Row, "Napon (kV)", kv, 1, 40, 6, 35);
        foreach (var s in file.Stations) if (s.Kv is { } kv) number("Stanice", s.Row, "Napon (kV)", kv, 1, 40, 6, 35);

        var medium = MediumIds(file);
        var supply = file.Supply;
        var high = supply?.Buses.Where(b => b.Id is not null).GroupBy(b => b.Id!).ToDictionary(g => g.Key, g => g.First()) ?? [];
        double? Kv(string? id) => id is null ? null : high.TryGetValue(id, out var b) ? b.Kv : medium.Contains(id) ? nominal : null;

        foreach (var s in file.Sources.Where(s => s.SupplyBus is not null))
        {
            if (supply is null) error("Napojne TS", s.Row, L($"VN sabirnica: datoteka nema list „{L(BusSheet)}“."));
            else if (!high.TryGetValue(s.SupplyBus!, out var bus)) error("Napojne TS", s.Row, L($"VN sabirnica: „{s.SupplyBus}“ ne postoji na listu {L(BusSheet)}."));
            else if (bus.Kv is { } kv && kv <= (s.Kv ?? nominal))
                error("Napojne TS", s.Row, L($"VN sabirnica: „{bus.Id}“ ima {kv:0.#} kV, a mora da ima viši napon od napojne TS."));
        }

        foreach (var c in file.Couplers ?? [])
        {
            if (c.From is null) missing(CouplerSheet, c.Row, "Od");
            if (c.To is null) missing(CouplerSheet, c.Row, "Do");
            if (c.From is null || c.To is null) continue;
            var known = (Medium: medium.Contains(c.From), High: high.ContainsKey(c.From));
            if (!known.Medium && !known.High) error(CouplerSheet, c.Row, L($"Od: sabirnica „{c.From}“ ne postoji."));
            else if (known.Medium ? !medium.Contains(c.To) : !high.ContainsKey(c.To))
                error(CouplerSheet, c.Row, L($"Do: „{c.To}“ mora da bude sabirnica istog postrojenja kao „{c.From}“."));
            else if (c.From == c.To) error(CouplerSheet, c.Row, L("Spojno polje spaja sabirnicu samu sa sobom."));
            else if (known.High && Kv(c.From) != Kv(c.To)) error(CouplerSheet, c.Row, L("Sabirnice spojnog polja moraju da imaju isti napon."));
            if (c.RatedA is { } amps) number(CouplerSheet, c.Row, "Nazivna struja (A)", amps, 1, 10_000, 200, 4000);
            if (c.End.Kind == SwitchKind.Fixed) error(CouplerSheet, c.Row, L("Aparat: spojno polje mora da ima prekidač ili rastavljač."));
        }
        var mediumSwitches = sectionSwitches.SelectMany(s => new[] { s.Start, s.End }).ToHashSet();
        foreach (var c in MediumCouplers(file).Where(c => mediumSwitches.Contains(CouplerSwitchId(c))))
            error(CouplerSheet, c.Row, L($"Oznaka aparata „{CouplerSwitchId(c)}“ već postoji na listu Deonice."));

        if (supply is null) return;
        unique(BusSheet, "Šifra", supply.Buses.Select(b => (b.Row, b.Id)));
        foreach (var b in supply.Buses)
        {
            if (b.Id is not null && medium.Contains(b.Id)) error(BusSheet, b.Row, L($"Šifra „{b.Id}“ postoji i među stanicama srednjeg napona."));
            number(BusSheet, b.Row, "Napon (kV)", b.Kv, 1, 400, 30, 220);
        }
        if (supply.Infeeds.Count == 0)
            messages.Add(new(MessageLevel.Error, L(InfeedSheet), L("List je prazan. Bez napajanja iz prenosne mreže nijedna sabirnica nema napon.")));

        void Bus(string sheet, int row, string column, string? id)
        {
            if (id is null) missing(sheet, row, column);
            else if (!high.ContainsKey(id)) error(sheet, row, L($"{L(column)}: sabirnica „{id}“ ne postoji na listu {L(BusSheet)}."));
        }
        void End(string sheet, int row, string name, SectionEnd end)
        {
            if (end.Kind == SwitchKind.Fixed && (end.Remote || !end.Closed))
                error(sheet, row, L($"{L(name)}: kraj bez aparata ne može da bude isključen ni daljinski upravljan."));
        }

        foreach (var l in supply.Lines)
        {
            Bus(LineSheet, l.Row, "Od", l.From);
            Bus(LineSheet, l.Row, "Do", l.To);
            if (l.From is not null && l.From == l.To) error(LineSheet, l.Row, L("Vod počinje i završava se na istoj sabirnici."));
            else if (Kv(l.From) is { } a && Kv(l.To) is { } b && a != b) error(LineSheet, l.Row, L($"Vod spaja sabirnice različitog napona ({a:0.#} i {b:0.#} kV)."));
            number(LineSheet, l.Row, "R (Ω)", l.ROhm, 0, 100, 0.01, 30);
            number(LineSheet, l.Row, "X (Ω)", l.XOhm, 0, 200, 0.05, 60);
            number(LineSheet, l.Row, "B (µS)", l.BMicroS, 0, 10_000, 0, 2000);
            number(LineSheet, l.Row, "Dozvoljena struja (A)", l.RatedA, 1, 5000, 100, 2000);
            End(LineSheet, l.Row, "Početak", l.Start);
            End(LineSheet, l.Row, "Kraj", l.End);
        }
        foreach (var t in supply.Transformers)
        {
            Bus(TransformerSheet, t.Row, "VN strana", t.High);
            Bus(TransformerSheet, t.Row, "NN strana", t.Low);
            if (Kv(t.High) is { } a && Kv(t.Low) is { } b && a <= b)
                error(TransformerSheet, t.Row, L($"VN strana mora da ima viši napon od NN strane ({a:0.#} i {b:0.#} kV)."));
            number(TransformerSheet, t.Row, "Snaga (MVA)", t.RatedMva, 0.1, 1000, 2, 300);
            number(TransformerSheet, t.Row, "Napon kratkog spoja (%)", t.UkPercent, 1, 30, 4, 20);
            number(TransformerSheet, t.Row, "Korak regulacije (%)", t.StepPercent, 0, 5, 0.5, 2.5);
            number(TransformerSheet, t.Row, "Broj položaja", t.Positions, 0, 40, 0, 20);
            if (t.TargetPercent is { } target) number(TransformerSheet, t.Row, "Ciljni napon (%)", target, 80, 120, 95, 110);
            End(TransformerSheet, t.Row, "VN", t.HighEnd);
            End(TransformerSheet, t.Row, "NN", t.LowEnd);
        }
        foreach (var i in supply.Infeeds)
        {
            Bus(InfeedSheet, i.Row, "VN sabirnica", i.Bus);
            number(InfeedSheet, i.Row, "Napon (%)", i.VoltagePercent, 80, 120, 95, 110);
            if (i.ShortCircuitMva is { } mva) number(InfeedSheet, i.Row, "Snaga kratkog spoja (MVA)", mva, 1, 1_000_000, 300, 50_000);
        }

        unique("VN vodovi i transformatori", "Šifra", supply.Lines.Select(l => (l.Row, (string?)LineId(l)))
            .Concat(supply.Transformers.Select(t => (t.Row, (string?)TransformerId(t)))));
        unique("VN aparati", "Oznaka aparata", SupplySwitchIds(file).Select(s => (s.Row, (string?)s.Id)));
    }

    /// <summary>Every switch of the supply network with the row it comes from.</summary>
    private static IEnumerable<(int Row, string Id)> SupplySwitchIds(NetworkFile file)
    {
        foreach (var l in file.Supply?.Lines ?? [])
        {
            yield return (l.Row, l.Start.Id ?? $"{l.From}/{LineId(l)}");
            yield return (l.Row, l.End.Id ?? $"{l.To}/{LineId(l)}");
        }
        foreach (var t in file.Supply?.Transformers ?? [])
        {
            yield return (t.Row, t.HighEnd.Id ?? $"{t.High}/{TransformerId(t)}");
            yield return (t.Row, t.LowEnd.Id ?? $"{t.Low}/{TransformerId(t)}");
        }
        foreach (var c in SupplyCouplers(file)) yield return (c.Row, CouplerSwitchId(c));
        foreach (var s in file.Sources.Where(s => s.SupplyBus is not null)) yield return (s.Row, SupplySwitchId(s));
    }

    private static SupplyNetwork? CreateSupply(NetworkFile file)
    {
        if (file.Supply is not { } supply) return null;
        var buses = supply.Buses.Select((b, i) => new SupplyBus(i, b.Id!, b.Name ?? b.Id!, b.Station ?? "", b.Kv!.Value, b.X ?? 0, b.Y ?? 0,
            b.MapY is null ? null : b.MapX, b.MapX is null ? null : b.MapY)).ToList();
        var index = buses.ToDictionary(b => b.Id, b => b.Index);
        var elements = new List<SupplyElement>();
        var switches = new List<SupplySwitch>();

        int Switch(string id, int bus, SectionEnd end, SwitchKind fallback = SwitchKind.CircuitBreaker)
        {
            switches.Add(new SupplySwitch(switches.Count, id, bus, elements.Count, end.Kind ?? fallback, end.Remote, end.Closed));
            return switches.Count - 1;
        }

        foreach (var l in supply.Lines)
        {
            var id = LineId(l);
            var (from, to) = (index[l.From!], index[l.To!]);
            var (a, b) = (Switch(l.Start.Id ?? $"{l.From}/{id}", from, l.Start), Switch(l.End.Id ?? $"{l.To}/{id}", to, l.End));
            elements.Add(new SupplyElement(elements.Count, id, SupplyKind.Line, from, to, a, b, l.ROhm!.Value, l.XOhm!.Value, l.BMicroS, l.RatedA!.Value));
        }
        foreach (var t in supply.Transformers)
        {
            var id = TransformerId(t);
            var (from, to) = (index[t.High!], index[t.Low!]);
            var (a, b) = (Switch(t.HighEnd.Id ?? $"{t.High}/{id}", from, t.HighEnd), Switch(t.LowEnd.Id ?? $"{t.Low}/{id}", to, t.LowEnd));
            var positions = (int)Math.Round(t.Positions);
            elements.Add(new SupplyElement(elements.Count, id, SupplyKind.Transformer, from, to, a, b, RatedMva: t.RatedMva!.Value,
                UkPercent: t.UkPercent!.Value, TapStepPercent: t.StepPercent, MinTap: -positions, MaxTap: positions, TargetPu: (t.TargetPercent ?? 0) / 100));
        }
        foreach (var c in SupplyCouplers(file))
        {
            var (from, to) = (index[c.From!], index[c.To!]);
            var (a, b) = (Switch(CouplerSwitchId(c), from, c.End), Switch($"{c.To}/{c.From}", to, new SectionEnd(null, SwitchKind.Fixed, false, true)));
            elements.Add(new SupplyElement(elements.Count, CouplerId(c), SupplyKind.Coupler, from, to, a, b, RatedA: c.RatedA ?? DefaultCouplerA));
        }
        for (var i = 0; i < file.Sources.Count; i++)
        {
            var s = file.Sources[i];
            if (s.SupplyBus is null) continue;
            var bus = index[s.SupplyBus];
            var end = s.SupplyEnd ?? new SectionEnd(null, SwitchKind.CircuitBreaker, true, true);
            elements.Add(new SupplyElement(elements.Count, s.Id!, SupplyKind.Substation, bus, i, Switch(SupplySwitchId(s), bus, end), -1));
        }
        var infeeds = supply.Infeeds.Select((x, i) => new Infeed(i, x.Id ?? x.Bus!, x.Name ?? x.Id ?? x.Bus!, index[x.Bus!],
            x.VoltagePercent / 100, x.ShortCircuitMva ?? 0)).ToList();
        return new SupplyNetwork { Buses = buses, Elements = elements, Switches = switches, Infeeds = infeeds };
    }

    /// <summary>The normal state, with only the substations that have supply in it as sources.</summary>
    private static Topology NormalTrace(GridModel model) => Topology.Trace(model, model.NormalState(), NormalSources(model));

    private static List<int>? NormalSources(GridModel model)
    {
        if (model.Supply is not { } supply) return null;
        var available = SupplyTopology.Trace(supply, supply.NormalState()).Available(model);
        return [.. Enumerable.Range(0, available.Length).Where(s => available[s])];
    }

    private static string Place(NetworkFile file, int branch) => branch < file.Sections.Count
        ? L($"{L("Deonice")}, red {file.Sections[branch].Row}")
        : L($"{L(CouplerSheet)}, red {MediumCouplers(file).ElementAt(branch - file.Sections.Count).Row}");

    /// <summary>Stations of one network must have one voltage, and a tie between two voltages must stay open.</summary>
    private static void CheckVoltages(NetworkFile file, GridModel model, Topology normal, List<ImportMessage> messages)
    {
        if (model.IsSingleVoltage) return;
        var rows = file.Stations.ToDictionary(s => s.Id!, s => s);
        foreach (var b in model.Buses.Where(b => !b.IsSource && normal.IsLive(b.Index)))
        {
            var source = model.Substations[normal.NodeSubstation[b.Index]];
            if (rows[b.Id].Kv is { } kv && kv != model.Kv(source.Bus))
                messages.Add(new(MessageLevel.Error, L($"{L("Stanice")}, red {rows[b.Id].Row}"),
                    L($"Napon (kV): stanica ima {kv:0.#} kV, a napaja se iz {source.Name}, koja ima {model.Kv(source.Bus):0.#} kV.")));
        }
        foreach (var br in model.Branches.Where(br => model.Kv(br.From) != model.Kv(br.To)))
            messages.Add(new(MessageLevel.Warning, Place(file, br.Index),
                L($"{br.Id} spaja mreže {model.Kv(br.From):0.#} i {model.Kv(br.To):0.#} kV. Brave ne dozvoljavaju da se uključi.")));
    }

    /// <summary>Both networks are solved together, because the supply voltages depend on what the substations draw.</summary>
    private static void CheckWithSupply(GridModel model, List<ImportMessage> messages)
    {
        void Warn(string place, string text) => messages.Add(new(MessageLevel.Warning, place, text));
        var supply = model.Supply!;
        var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15), TimeSpan.FromHours(24));
        var (topology, flow, high) = SupplyFlow.SolveBoth(model, model.NormalState(), supply.NormalState(), loads,
            new int[model.Substations.Count], new int[supply.Elements.Count]);

        var dead = supply.Buses.Where(b => !high.Topology.Live[b.Index]).Select(b => b.Id).ToList();
        if (dead.Count > 0) Warn(L(BusSheet), L($"Bez napona u osnovnom stanju: {List(dead)}."));
        var unsupplied = model.Substations.Where(s => !high.Available[s.Index]).Select(s => s.Name).ToList();
        if (unsupplied.Count > 0) Warn(L("Napojne TS"), L($"Bez napajanja iz mreže 110 i 35 kV u osnovnom stanju: {List(unsupplied)}."));
        if (!high.Converged)
        {
            messages.Add(new(MessageLevel.Error, L(LineSheet),
                L("Proračun mreže 110 i 35 kV nema rešenje za vršnu potrošnju. Proveri jedinice otpora i reaktanse vodova i snagu transformatora.")));
            return;
        }
        var overloaded = supply.Elements.Where(e => e.Kind != SupplyKind.Substation && high.LoadingPercent[e.Index] > 100).ToList();
        if (overloaded.Count > 0)
            Warn(L(LineSheet), L($"Pri vršnoj potrošnji su preopterećeni: {List(overloaded.Select(e => $"{e.Id} {high.LoadingPercent[e.Index]:0}%"))}."));
        var off = supply.Buses.Where(b => Math.Abs(high.VoltagePu[b.Index] - 1) > 0.1).ToList();
        if (off.Count > 0)
            Warn(L(BusSheet), L($"Pri vršnoj potrošnji napon odstupa više od 10%: {List(off.Select(b => $"{b.Id} {high.VoltagePu[b.Index] * 100:0}%"))}."));

        foreach (var s in model.Substations.Where(s => high.Available[s.Index]))
        {
            var place = L($"Napojna {s.Name}");
            if (!flow.SubstationConverged[s.Index])
            {
                messages.Add(new(MessageLevel.Error, place,
                    L("Proračun tokova snaga nema rešenje za vršnu potrošnju. Najčešći uzrok je pogrešna jedinica za dužinu, otpor ili snagu.")));
                continue;
            }
            if (flow.SubstationLoadingPercent[s.Index] > 100)
                Warn(place, L($"Vršna potrošnja opterećuje transformator {flow.SubstationLoadingPercent[s.Index]:0}%."));
            var mine = model.Branches.Where(b => topology.NodeSubstation[b.From] == s.Index).ToList();
            var hot = mine.Where(b => flow.LoadingPercent[b.Index] > 100).OrderByDescending(b => flow.LoadingPercent[b.Index]).ToList();
            if (hot.Count > 0)
                Warn(place, L($"Pri vršnoj potrošnji su preopterećene deonice: {List(hot.Select(b => $"{b.Id} {flow.LoadingPercent[b.Index]:0}%"))}."));
            var low = model.Buses.Where(b => topology.NodeSubstation[b.Index] == s.Index && flow.VoltagePu[b.Index] < SwitchingPlanner.MinVoltagePu)
                .OrderBy(b => flow.VoltagePu[b.Index]).ToList();
            if (low.Count > 0)
                Warn(place, L($"Pri vršnoj potrošnji je napon ispod {SwitchingPlanner.MinVoltagePu * 100:0}%: {List(low.Select(b => $"{b.Id} {flow.VoltagePu[b.Index] * 100:0}%"))}."));
        }
        if (model.TotalCustomers == 0) Warn(L("Stanice"), L("Nijedna stanica nema potrošače, pa FLISR ne zna koga prvo da napaja."));
        var heads = model.Feeders.Select(f => f.HeadSwitch).ToHashSet();
        if (!model.Switches.Any(s => s.Remote && !heads.Contains(s.Index) && !model.Branches[s.Branch].Coupler))
            Warn(L("Deonice"), L("Van napojnih TS nema daljinskih aparata, pa FLISR ne može sam da izoluje kvar."));
    }
}
