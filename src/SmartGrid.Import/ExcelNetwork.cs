using ClosedXML.Excel;
using SmartGrid.Core;
using static SmartGrid.Import.NetworkBuilder;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>Reads and writes the network workbook. Both directions use the same column names.</summary>
public static class ExcelNetwork
{
    private const string General = "Mreža", Sources = "Napojne TS", Stations = "Stanice", Cables = "Vodovi", Sections = "Deonice";

    private static readonly (string Text, SwitchKind Value)[] Kinds =
        [("Prekidač", SwitchKind.CircuitBreaker), ("Rastavljač", SwitchKind.LoadBreak), ("Nema", SwitchKind.Fixed)];
    private static readonly (string Text, LoadProfile Value)[] Profiles =
        [("Domaćinstva", LoadProfile.Residential), ("Poslovni", LoadProfile.Commercial), ("Industrija", LoadProfile.Industrial)];
    private static readonly (string Text, DiagramKind Value)[] Diagrams =
        [("Automatska", DiagramKind.Automatic), ("Geografska", DiagramKind.Geographic), ("Crtana", DiagramKind.Drawn)];
    private static readonly (string Text, bool Value)[] Positions = [("Uključen", true), ("Isključen", false)];

    public static ImportResult Import(Stream stream, string fallbackName)
    {
        var messages = new List<ImportMessage>();
        var file = Open(stream, messages, Read);
        return file is null ? new(null, messages) : NetworkBuilder.Build(file with { Name = file.Name ?? fallbackName }, messages);
    }

    // ---- reading -----------------------------------------------------------------------------

    private static NetworkFile? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        var general = Table.Open(book, General, messages, "Naziv", "Napon (kV)");
        var sources = Table.Open(book, Sources, messages, "Šifra", "Snaga (MVA)", "Napon kratkog spoja (%)");
        var stations = Table.Open(book, Stations, messages, "Šifra", "Vršna snaga (kW)", "Potrošača");
        var cables = Table.Open(book, Cables, messages, "Naziv", "R (Ω/km)", "X (Ω/km)", "Dozvoljena struja (A)");
        var sections = Table.Open(book, Sections, messages, "Od", "Do", "Dužina (km)", "Vod", "Početak: aparat", "Kraj: aparat");
        var couplers = Table.Optional(book, CouplerSheet, messages, "Od", "Do");
        var low = Table.Optional(book, LowFeederSheet, messages, "Stanica", "Izvod");
        var plants = Table.Optional(book, PlantSheet, messages, "Šifra", "Stanica", "Instalisana snaga (kWp)");
        var protections = Table.Optional(book, ProtectionSheet, messages, "Prekidač", "I> (A)", "t> (s)");
        var supply = ReadSupply(book, messages);
        if (general is null || sources is null || stations is null || cables is null || sections is null) return null;
        if ((couplers is null && Table.Exists(book, CouplerSheet)) || messages.Any(m => m.Level == MessageLevel.Error)) return null;

        var first = general.Rows().FirstOrDefault();
        return new NetworkFile(
            first?.Text("Naziv"), first?.Number("Napon (kV)"), first?.Choice("Šema", Diagrams) ?? DiagramKind.Automatic,
            [.. sources.Rows().Select(r => new SourceRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Snaga (MVA)"),
                r.Number("Napon kratkog spoja (%)"), r.Number("X"), r.Number("Y"), r.Number("Napon (kV)"), r.Text("VN sabirnica"),
                new[] { "oznaka", "aparat", "daljinski", "stanje" }.Any(c => r.Text($"VN: {c}") is not null) ? SupplyEnd(r, "VN") : null, r.Number(SupplyMvaColumn)))],
            [.. stations.Rows().Select(r => new StationRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Vršna snaga (kW)"),
                r.Number("Cos φ") ?? 0.95, r.Number("Potrošača"), r.Choice("Tip potrošnje", Profiles) ?? LoadProfile.Residential,
                r.Number("Solarna snaga (kWp)") ?? 0, r.Number("X"), r.Number("Y"), r.Number("Napon (kV)")))],
            [.. cables.Rows().Select(r => new CableRow(r.Index, r.Text("Naziv"), r.Number("R (Ω/km)"), r.Number("X (Ω/km)"),
                r.Number("Dozvoljena struja (A)"), r.Number(ShortTimeColumn)))],
            [.. sections.Rows().Select(r => new SectionRow(r.Index, r.Text("Šifra"), r.Text("Od"), r.Text("Do"), r.Number("Dužina (km)"),
                r.Text("Vod"), r.Text("Izvod"), End(r, "Početak"), End(r, "Kraj")))],
            couplers is null ? null : [.. couplers.Rows().Select(r => new CouplerRow(r.Index, r.Text("Šifra"), r.Text("Od"), r.Text("Do"),
                r.Number("Nazivna struja (A)"), SupplyEnd(r, "Aparat")))],
            supply,
            low is null ? null : [.. low.Rows().Select(r => new LowFeederRow(r.Index, r.Text("Stanica"), r.Text("Izvod"), r.Text("Naziv"), r.Number("Osigurač (A)")))],
            plants is null ? null : [.. plants.Rows().Select(r => new PlantRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Text("Stanica"),
                r.Number("Instalisana snaga (kWp)"), r.Number("Odobrena snaga (kW)")))],
            protections is null ? null : [.. protections.Rows().Select(r => new ProtectionRow(r.Index, r.Text("Prekidač"), r.Number("I> (A)"), r.Number("t> (s)"),
                r.Number("I>> (A)"), r.Number("t>> (s)"), r.Number("Moć prekidanja (kA)")))]);

        static SectionEnd End(Row r, string end) => new(r.Text($"{end}: oznaka"), r.Choice($"{end}: aparat", Kinds),
            r.Choice($"{end}: daljinski", YesNo) ?? false, r.Choice($"{end}: stanje", Positions) ?? true);
    }

    /// <summary>Apparatus of the supply network and of couplers is usually a remote breaker, so that is what an empty cell means.</summary>
    private static SectionEnd SupplyEnd(Row r, string end) => new(r.Text($"{end}: oznaka"), r.Choice($"{end}: aparat", Kinds) ?? SwitchKind.CircuitBreaker,
        r.Choice($"{end}: daljinski", YesNo) ?? true, r.Choice($"{end}: stanje", Positions) ?? true);

    private static SupplyFile? ReadSupply(XLWorkbook book, List<ImportMessage> messages)
    {
        if (!Table.Exists(book, BusSheet))
        {
            foreach (var sheet in new[] { LineSheet, TransformerSheet, InfeedSheet }.Where(s => Table.Exists(book, s)))
                messages.Add(new(MessageLevel.Error, "Datoteka", $"Postoji list „{sheet}“, a nedostaje list „{BusSheet}“."));
            return null;
        }
        var buses = Table.Open(book, BusSheet, messages, "Šifra", "Napon (kV)");
        var lines = Table.Optional(book, LineSheet, messages, "Od", "Do", "R (Ω)", "X (Ω)", "Dozvoljena struja (A)");
        var transformers = Table.Optional(book, TransformerSheet, messages, "VN strana", "NN strana", "Snaga (MVA)", "Napon kratkog spoja (%)");
        var infeeds = Table.Open(book, InfeedSheet, messages, "VN sabirnica");
        if (buses is null || infeeds is null) return null;
        return new SupplyFile(
            [.. buses.Rows().Select(r => new SupplyBusRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Text("Stanica"), r.Number("Napon (kV)"),
                r.Number("X"), r.Number("Y")))],
            lines is null ? [] : [.. lines.Rows().Select(r => new SupplyLineRow(r.Index, r.Text("Šifra"), r.Text("Od"), r.Text("Do"),
                r.Number("R (Ω)"), r.Number("X (Ω)"), r.Number("B (µS)") ?? 0, r.Number("Dozvoljena struja (A)"), SupplyEnd(r, "Početak"), SupplyEnd(r, "Kraj")))],
            transformers is null ? [] : [.. transformers.Rows().Select(r => new SupplyTransformerRow(r.Index, r.Text("Šifra"), r.Text("VN strana"),
                r.Text("NN strana"), r.Number("Snaga (MVA)"), r.Number("Napon kratkog spoja (%)"), r.Number("Korak regulacije (%)") ?? 1.5,
                r.Number("Broj položaja") ?? 0, r.Number("Ciljni napon (%)"), SupplyEnd(r, "VN"), SupplyEnd(r, "NN")))],
            [.. infeeds.Rows().Select(r => new InfeedRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Text("VN sabirnica"),
                r.Number("Napon (%)") ?? 100, r.Number("Snaga kratkog spoja (MVA)")))]);
    }

    // ---- writing -----------------------------------------------------------------------------

    public static byte[] Export(GridModel model)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);

        var coordinates = model.Diagram != DiagramKind.Automatic;
        XLCellValue At(double value) => coordinates ? value : Blank.Value;
        XLCellValue Kv(double kv) => kv > 0 ? kv : Blank.Value;
        var supply = model.Supply;
        var single = model.IsSingleVoltage;

        Write(book, General, ["Naziv", "Napon (kV)", "Šema"], [[model.Name, model.NominalKv, Name(Diagrams, model.Diagram)]],
            ("Šema", Names(Diagrams)));
        Write(book, Sources, ["Šifra", "Naziv", "Snaga (MVA)", "Napon kratkog spoja (%)", "X", "Y", "Napon (kV)", SupplyMvaColumn,
                .. supply is null ? Array.Empty<string>() : ["VN sabirnica", "VN: oznaka", "VN: aparat", "VN: daljinski", "VN: stanje"]],
            model.Substations.Select(s => (XLCellValue[])[model.Buses[s.Bus].Id, s.Name, s.RatedMva, s.ShortCircuitPercent,
                At(model.Buses[s.Bus].X), At(model.Buses[s.Bus].Y), Kv(model.Buses[s.Bus].Kv), Kv(s.SupplyMva), .. SupplyOf(s.Index)]),
            supply is null ? [] : [("VN: aparat", Names(Kinds)), ("VN: daljinski", Names(YesNo)), ("VN: stanje", Names(Positions))]);
        Write(book, Stations, ["Šifra", "Naziv", "Vršna snaga (kW)", "Cos φ", "Potrošača", "Tip potrošnje", "Solarna snaga (kWp)", "X", "Y",
                .. single ? Array.Empty<string>() : ["Napon (kV)"]],
            model.Buses.Where(b => !b.IsSource).Select(b => (XLCellValue[])[b.Id, b.Name, b.PeakKw, b.PowerFactor, b.Customers,
                Name(Profiles, b.Profile), b.PvKwp, At(b.X), At(b.Y), .. single ? Array.Empty<XLCellValue>() : [Kv(b.Kv)]]), ("Tip potrošnje", Names(Profiles)));
        var sections = model.Branches.Where(b => !b.Coupler).ToList();
        Write(book, Cables, ["Naziv", "R (Ω/km)", "X (Ω/km)", "Dozvoljena struja (A)", ShortTimeColumn],
            sections.Select(b => b.Cable).Distinct().Select(c => (XLCellValue[])[c.Name, c.ROhmPerKm, c.XOhmPerKm, c.AmpacityA, Kv(c.ShortTimeKa)]));

        var feeders = model.Feeders.GroupBy(f => model.Switches[f.HeadSwitch].Branch).ToDictionary(g => g.Key, g => g.ToList());
        Write(book, Sections, ["Šifra", "Od", "Do", "Dužina (km)", "Vod", "Izvod",
                "Početak: oznaka", "Početak: aparat", "Početak: daljinski", "Početak: stanje",
                "Kraj: oznaka", "Kraj: aparat", "Kraj: daljinski", "Kraj: stanje"],
            sections.Select(b => (XLCellValue[])[b.Id, model.Buses[b.From].Id, model.Buses[b.To].Id, b.LengthKm, b.Cable.Name,
                // A line between two substations is a feeder of both; the import names it after the section.
                feeders.TryGetValue(b.Index, out var f) && f.Count == 1 ? f[0].Id : Blank.Value, .. End(b.SwitchFrom), .. End(b.SwitchTo)]),
            ("Početak: aparat", Names(Kinds)), ("Početak: daljinski", Names(YesNo)), ("Početak: stanje", Names(Positions)),
            ("Kraj: aparat", Names(Kinds)), ("Kraj: daljinski", Names(YesNo)), ("Kraj: stanje", Names(Positions)));

        var couplers = model.Branches.Where(b => b.Coupler).Select(b => (XLCellValue[])[b.Id, model.Buses[b.From].Id, model.Buses[b.To].Id,
            b.Cable.AmpacityA, .. Apparatus(model.Switches[b.SwitchFrom].Id, model.Switches[b.SwitchFrom].Kind, model.Switches[b.SwitchFrom].Remote,
                model.Switches[b.SwitchFrom].NormallyClosed)]).ToList();
        if (supply is not null)
            couplers.AddRange(supply.Elements.Where(e => e.Kind == SupplyKind.Coupler).Select(e => (XLCellValue[])[e.Id, supply.Buses[e.From].Id,
                supply.Buses[e.To].Id, e.RatedA, .. SupplyApparatus(e.SwitchFrom)]));
        if (couplers.Count > 0)
            Write(book, CouplerSheet, ["Šifra", "Od", "Do", "Nazivna struja (A)", "Aparat: oznaka", "Aparat: aparat", "Aparat: daljinski", "Aparat: stanje"],
                couplers, ("Aparat: aparat", Names(Kinds)), ("Aparat: daljinski", Names(YesNo)), ("Aparat: stanje", Names(Positions)));

        if (supply is not null) WriteSupply(book, supply);
        // Written even when it is empty, so that whoever fills the file in sees what it looks like.
        Write(book, LowFeederSheet, ["Stanica", "Izvod", "Naziv", "Osigurač (A)"],
            model.LowFeeders.Select(f => (XLCellValue[])[f.Station, f.Id, f.Name, f.FuseA is { } a ? a : Blank.Value]));
        Write(book, PlantSheet, ["Šifra", "Naziv", "Stanica", "Instalisana snaga (kWp)", "Odobrena snaga (kW)"],
            model.Plants.Select(p => (XLCellValue[])[p.Id, p.Name, model.Buses[p.Bus].Id, p.Kwp, p.Kw]));
        Write(book, ProtectionSheet, ["Prekidač", "I> (A)", "t> (s)", "I>> (A)", "t>> (s)", "Moć prekidanja (kA)"],
            model.Protections.Select(p => (XLCellValue[])[model.Switches[p.Switch].Id, p.PickupA, p.TimeS, Kv(p.HighA ?? 0), p.HighA is null ? Blank.Value : p.HighTimeS, Kv(p.BreakingKa ?? 0)]));
        return Save(book);

        XLCellValue[] End(int sw)
        {
            var s = model.Switches[sw];
            return s.IsOperable
                ? [s.Id, Name(Kinds, s.Kind), Name(YesNo, s.Remote), Name(Positions, s.NormallyClosed)]
                : [Blank.Value, Name(Kinds, s.Kind), Blank.Value, Blank.Value];
        }

        XLCellValue[] SupplyOf(int substation)
        {
            if (supply is null) return [];
            var e = supply.ElementOf(substation);
            return e < 0 ? [Blank.Value, Blank.Value, Blank.Value, Blank.Value, Blank.Value]
                : [supply.Buses[supply.Elements[e].From].Id, .. SupplyApparatus(supply.Elements[e].SwitchFrom)];
        }

        XLCellValue[] SupplyApparatus(int sw)
        {
            var s = supply!.Switches[sw];
            return Apparatus(s.Id, s.Kind, s.Remote, s.NormallyClosed);
        }
    }

    private static XLCellValue[] Apparatus(string id, SwitchKind kind, bool remote, bool closed) =>
        [id, Name(Kinds, kind), Name(YesNo, remote), Name(Positions, closed)];

    private static void WriteSupply(XLWorkbook book, SupplyNetwork supply)
    {
        var lists = new[] { ("aparat", Names(Kinds)), ("daljinski", Names(YesNo)), ("stanje", Names(Positions)) };
        (string, string)[] For(params string[] ends) => [.. ends.SelectMany(end => lists.Select(l => ($"{end}: {l.Item1}", l.Item2)))];
        XLCellValue[] Ends(SupplyElement e) => [.. e.SwitchIndexes.SelectMany(sw =>
            supply.Switches[sw] is var s ? Apparatus(s.Id, s.Kind, s.Remote, s.NormallyClosed) : [])];
        string[] EndColumns(params string[] ends) => [.. ends.SelectMany(end => new[] { "oznaka", "aparat", "daljinski", "stanje" }.Select(c => $"{end}: {c}"))];

        Write(book, BusSheet, ["Šifra", "Naziv", "Stanica", "Napon (kV)", "X", "Y"],
            supply.Buses.Select(b => (XLCellValue[])[b.Id, b.Name, b.Station, b.Kv, b.X, b.Y]));
        Write(book, LineSheet, ["Šifra", "Od", "Do", "R (Ω)", "X (Ω)", "B (µS)", "Dozvoljena struja (A)", .. EndColumns("Početak", "Kraj")],
            supply.Elements.Where(e => e.Kind == SupplyKind.Line).Select(e => (XLCellValue[])[e.Id, supply.Buses[e.From].Id, supply.Buses[e.To].Id,
                e.ROhm, e.XOhm, e.BMicroS, e.RatedA, .. Ends(e)]), For("Početak", "Kraj"));
        Write(book, TransformerSheet, ["Šifra", "VN strana", "NN strana", "Snaga (MVA)", "Napon kratkog spoja (%)", "Korak regulacije (%)",
                "Broj položaja", "Ciljni napon (%)", .. EndColumns("VN", "NN")],
            supply.Elements.Where(e => e.Kind == SupplyKind.Transformer).Select(e => (XLCellValue[])[e.Id, supply.Buses[e.From].Id, supply.Buses[e.To].Id,
                e.RatedMva, e.UkPercent, e.TapStepPercent, e.MaxTap, e.TargetPu > 0 ? e.TargetPu * 100 : Blank.Value, .. Ends(e)]), For("VN", "NN"));
        Write(book, InfeedSheet, ["Šifra", "Naziv", "VN sabirnica", "Napon (%)", "Snaga kratkog spoja (MVA)"],
            supply.Infeeds.Select(i => (XLCellValue[])[i.Id, i.Name, supply.Buses[i.Bus].Id, i.VoltagePu * 100,
                i.ShortCircuitMva > 0 ? i.ShortCircuitMva : Blank.Value]));
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava ova datoteka",
        "Datoteka opisuje mrežu srednjeg napona jedne oblasti, a po želji i mrežu 110 i 35 kV iznad nje. Nazivi listova i kolona moraju da ostanu isti. Redosled kolona nije važan, a dodatne kolone se preskaču.",
        "",
        "Mreža: naziv, nazivni napon i vrsta šeme. „Automatska“ šema se crta iz veza i ne traži koordinate. „Geografska“ koristi koordinate X (istok) i Y (sever), u metrima ili stepenima. „Crtana“ koristi koordinate šeme na kojoj Y raste nadole.",
        "Napojne TS: po jedan red za svaki transformator koji napaja svoju sekciju sabirnica srednjeg napona. Snaga i napon kratkog spoja su podaci tog transformatora. Prazan „Napon (kV)“ znači napon mreže, a 20 se upisuje za sekciju od 20 kV.",
        "Stanice: transformatorske stanice i čvorišta. Čvorište bez potrošnje, na primer račva na nadzemnom vodu, ima snagu 0 i 0 potrošača. Prazno Cos φ znači 0,95, a prazan tip potrošnje znači Domaćinstva. Stanica dobija napon napojne TS iz koje se napaja.",
        "Vodovi: tipovi kablova i užadi. Otpor i reaktansa su po kilometru i po fazi.",
        "Deonice: kablovi i nadzemni vodovi između dve stanice. Za svaki kraj se upisuje šta stoji između sabirnice i voda: Prekidač, Rastavljač ili Nema.",
        "Početak je kraj kod stanice iz kolone „Od“, a Kraj je kod stanice iz kolone „Do“. Prazno „daljinski“ znači Ne, a prazno „stanje“ znači Uključen.",
        "Stanje je osnovno uklopno stanje. Mreža srednjeg napona u njemu mora da bude bez petlji i bez paralelnog rada dve napojne TS.",
        "Deonica koja polazi iz napojne TS je izvod i na tom kraju mora da ima prekidač. U kolonu „Izvod“ se upisuje njegov naziv.",
        "Oznaka aparata mora da bude jedinstvena. Ako je prazna, pravi se od šifara stanica. Po oznaci se pri sledećem uvozu prepoznaje isti aparat, pa je ne menjaj bez potrebe.",
        "",
        "Spojna polja (nije obavezan list): spoj dve sekcije sabirnica istog postrojenja. Aparat je kod sabirnice iz kolone „Od“. Za aparate spojnih polja i mreže 110 i 35 kV prazna vrsta znači Prekidač, prazno „daljinski“ znači Da, a prazno „stanje“ znači Uključen.",
        "Mreža 110 i 35 kV (nije obavezna): VN sabirnice su sekcije sabirnica sa nazivnim naponom i nazivom stanice. VN vodovi imaju ukupan otpor i reaktansu po fazi u omima i ukupnu susceptansu u mikrosimensima.",
        "VN transformatori spajaju sabirnicu višeg i nižeg napona. Ciljni napon se upisuje samo za transformator sa automatskom regulacijom, u procentima nazivnog napona NN strane.",
        "Napajanje: tačke preuzimanja iz prenosne mreže. Bez snage kratkog spoja tačka drži napon pod svakim opterećenjem.",
        "Napojna TS se vezuje za mrežu 110 i 35 kV upisom VN sabirnice na listu Napojne TS. Aparat na toj strani transformatora se opisuje kolonama „VN: …“.",
        "Izvodi 0,4 kV (nije obavezan list): niskonaponski izvodi trafostanica. Oznaka izvoda mora da bude jedinstvena u svojoj stanici. Naziv i nazivna struja osigurača mogu da ostanu prazni. Koje merno mesto je na kom izvodu piše u spisku mernih mesta, a ne ovde.",
        "",
        "Elektrane (nije obavezan list): solarne elektrane koje dispečer vodi pojedinačno. Šifra mora da bude jedinstvena, a „Stanica“ je stanica na koju je elektrana priključena. „Odobrena snaga“ je najveća snaga koju elektrana sme da predaje u mrežu. Ako je prazna, jednaka je instalisanoj.",
        "Male elektrane na krovovima ne idu na taj list. Njihova ukupna snaga se upisuje u kolonu „Solarna snaga (kWp)“ na listu Stanice. Istu elektranu ne upisuj na oba mesta.",
        "",
        "Zaštita (nije obavezan list): podešenja prekostrujne zaštite. U kolonu „Prekidač“ ide oznaka aparata sa lista Deonice ili Spojna polja, a aparat mora da bude vrste Prekidač. Sve struje su primarne, u amperima. Ako se brzi stepen I>> ne koristi, ostavi prazne obe njegove kolone. Moć prekidanja prekidača može da ostane prazna.",
        "Za proračun struja kvara upiši i „Snagu kratkog spoja VN“ na listu Napojne TS, ako mreža 110 i 35 kV nije opisana. Bez nje se računa da je mreža iznad neograničeno jaka, pa su stvarne struje kvara manje od izračunatih. Kratkotrajna struja na listu Vodovi je struja koju vod izdrži jednu sekundu.",
        "",
        "Listovi su popunjeni podacima mreže iz koje je datoteka preuzeta. Obriši ih pre unosa druge mreže.",
    ];
}
