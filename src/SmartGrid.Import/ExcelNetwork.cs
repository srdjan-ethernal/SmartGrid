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

    public static ImportResult Import(Stream stream, string fallbackName) => ImportRows(stream, fallbackName).Result;

    /// <summary>Also gives the rows, which exist even when they contain mistakes. They are null when a sheet or a column is missing.</summary>
    public static (ImportResult Result, NetworkFile? File) ImportRows(Stream stream, string fallbackName)
    {
        var messages = new List<ImportMessage>();
        if (Open(stream, messages, Read) is not { } rows) return (new(null, messages), null);
        var file = rows with { Name = rows.Name ?? fallbackName };
        return (NetworkBuilder.Build(file, messages), file);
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
        var routes = Table.Optional(book, RouteSheet, messages, "Deonica", "X", "Y");
        var capacitors = Table.Optional(book, CapacitorSheet, messages, "Šifra", "Stanica", "Snaga (kvar)");
        var regulators = Table.Optional(book, RegulatorSheet, messages, "Šifra", "Deonica");
        var supply = ReadSupply(book, messages);
        if (general is null || sources is null || stations is null || cables is null || sections is null) return null;
        if ((couplers is null && Table.Exists(book, CouplerSheet)) || messages.Any(m => m.Level == MessageLevel.Error)) return null;

        var first = general.Rows().FirstOrDefault();
        return new NetworkFile(
            first?.Text("Naziv"), first?.Number("Napon (kV)"), first?.Choice("Šema", Diagrams) ?? DiagramKind.Automatic,
            [.. sources.Rows().Select(r => new SourceRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Snaga (MVA)"),
                r.Number("Napon kratkog spoja (%)"), r.Number("X"), r.Number("Y"), r.Number("Napon (kV)"), r.Text("VN sabirnica"),
                new[] { "oznaka", "aparat", "daljinski", "stanje" }.Any(c => r.Text($"VN: {c}") is not null) ? SupplyEnd(r, "VN") : null, r.Number(SupplyMvaColumn),
                r.Number(MapX), r.Number(MapY)))],
            [.. stations.Rows().Select(r => new StationRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Vršna snaga (kW)"),
                r.Number("Cos φ") ?? 0.95, r.Number("Potrošača"), r.Choice("Tip potrošnje", Profiles) ?? LoadProfile.Residential,
                r.Number("Solarna snaga (kWp)") ?? 0, r.Number("X"), r.Number("Y"), r.Number("Napon (kV)"), r.Number(MapX), r.Number(MapY)))],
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
                r.Number("I>> (A)"), r.Number("t>> (s)"), r.Number("Moć prekidanja (kA)"))
            {
                PickupA2 = r.Number("I> grupa 2 (A)"), TimeS2 = r.Number("t> grupa 2 (s)"), HighA2 = r.Number("I>> grupa 2 (A)"), HighTimeS2 = r.Number("t>> grupa 2 (s)"),
            })],
            routes is null ? null : [.. routes.Rows().Select(r => new RouteRow(r.Index, r.Text("Deonica"), r.Number("Redni broj"), r.Number("X"), r.Number("Y")))])
        {
            Capacitors = capacitors is null ? null : [.. capacitors.Rows().Select(r => new CapacitorRow(r.Index, r.Text("Šifra"), r.Text("Stanica"), r.Number("Snaga (kvar)"),
                r.Choice("Uklopiva", YesNo)))],
            Regulators = regulators is null ? null : [.. regulators.Rows().Select(r => new RegulatorRow(r.Index, r.Text("Šifra"), r.Text("Deonica"), r.Number("Ciljni napon (%)"),
                r.Number("Opseg (%)"), r.Number("Položaja na svaku stranu")))],
        };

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
                messages.Add(new(MessageLevel.Error, L("Datoteka"), L($"Postoji list „{Say(sheet)}“, a nedostaje list „{Say(BusSheet)}“.")));
            return null;
        }
        var buses = Table.Open(book, BusSheet, messages, "Šifra", "Napon (kV)");
        var lines = Table.Optional(book, LineSheet, messages, "Od", "Do", "R (Ω)", "X (Ω)", "Dozvoljena struja (A)");
        var transformers = Table.Optional(book, TransformerSheet, messages, "VN strana", "NN strana", "Snaga (MVA)", "Napon kratkog spoja (%)");
        var infeeds = Table.Open(book, InfeedSheet, messages, "VN sabirnica");
        if (buses is null || infeeds is null) return null;
        // In an empty form these sheets stay empty when that network is not described.
        if (!buses.Rows().Any() && !infeeds.Rows().Any() && lines?.Rows().Any() != true && transformers?.Rows().Any() != true) return null;
        return new SupplyFile(
            [.. buses.Rows().Select(r => new SupplyBusRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Text("Stanica"), r.Number("Napon (kV)"),
                r.Number("X"), r.Number("Y"), r.Number(MapX), r.Number(MapY)))],
            lines is null ? [] : [.. lines.Rows().Select(r => new SupplyLineRow(r.Index, r.Text("Šifra"), r.Text("Od"), r.Text("Do"),
                r.Number("R (Ω)"), r.Number("X (Ω)"), r.Number("B (µS)") ?? 0, r.Number("Dozvoljena struja (A)"), SupplyEnd(r, "Početak"), SupplyEnd(r, "Kraj")))],
            transformers is null ? [] : [.. transformers.Rows().Select(r => new SupplyTransformerRow(r.Index, r.Text("Šifra"), r.Text("VN strana"),
                r.Text("NN strana"), r.Number("Snaga (MVA)"), r.Number("Napon kratkog spoja (%)"), r.Number("Korak regulacije (%)") ?? 1.5,
                r.Number("Broj položaja") ?? 0, r.Number("Ciljni napon (%)"), SupplyEnd(r, "VN"), SupplyEnd(r, "NN")))],
            [.. infeeds.Rows().Select(r => new InfeedRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Text("VN sabirnica"),
                r.Number("Napon (%)") ?? 100, r.Number("Snaga kratkog spoja (MVA)")))]);
    }

    // ---- writing -----------------------------------------------------------------------------

    public static byte[] Export(GridModel model) => Export(NetworkRows.Of(model));

    /// <summary>An empty workbook with every sheet, also the ones that are not required.</summary>
    public static byte[] Form() => Export(new NetworkFile(null, null, DiagramKind.Automatic, [], [], [], [], [], new([], [], [], [])), form: true);

    /// <summary>Also for rows that are not complete, for example from a CIM file, so that what is missing can be added by hand.</summary>
    public static byte[] Export(NetworkFile file) => Export(file, form: false);

    private static byte[] Export(NetworkFile file, bool form)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, form ? [.. Guide[..^1], "Listovi „Mreža“, „Napojne TS“, „Stanice“, „Vodovi“ i „Deonice“ su obavezni. Ostali mogu da ostanu prazni."] : Guide);

        var supply = file.Supply;
        var single = file.Stations.All(s => s.Kv is null);
        // A geographic diagram is already on the map.
        var map = file.Diagram != DiagramKind.Geographic;
        string[] mapColumns = map ? [MapX, MapY] : [];

        Write(book, General, ["Naziv", "Napon (kV)", "Šema"], [[file.Name, file.NominalKv, Name(Diagrams, file.Diagram)]],
            ("Šema", Names(Diagrams)));
        Write(book, Sources, ["Šifra", "Naziv", "Snaga (MVA)", "Napon kratkog spoja (%)", "X", "Y", .. mapColumns, "Napon (kV)", SupplyMvaColumn,
                .. supply is null ? Array.Empty<string>() : ["VN sabirnica", .. EndColumns("VN")]],
            file.Sources.Select(s => (XLCellValue[])[s.Id, s.Name, s.RatedMva, s.ShortCircuitPercent, s.X, s.Y, .. Map(s.MapX, s.MapY), s.Kv, s.SupplyMva,
                .. supply is null ? Array.Empty<XLCellValue>() : [s.SupplyBus, .. Apparatus(s.SupplyEnd)]]),
            supply is null ? [] : Choices("VN"));
        Write(book, Stations, ["Šifra", "Naziv", "Vršna snaga (kW)", "Cos φ", "Potrošača", "Tip potrošnje", "Solarna snaga (kWp)", "X", "Y", .. mapColumns,
                .. single ? Array.Empty<string>() : ["Napon (kV)"]],
            file.Stations.Select(s => (XLCellValue[])[s.Id, s.Name, s.PeakKw, s.PowerFactor, s.Customers, Name(Profiles, s.Profile), s.PvKwp, s.X, s.Y,
                .. Map(s.MapX, s.MapY), .. single ? Array.Empty<XLCellValue>() : [s.Kv]]), ("Tip potrošnje", Names(Profiles)));
        Write(book, Cables, ["Naziv", "R (Ω/km)", "X (Ω/km)", "Dozvoljena struja (A)", ShortTimeColumn],
            file.Cables.Select(c => (XLCellValue[])[c.Name, c.ROhmPerKm, c.XOhmPerKm, c.AmpacityA, c.ShortTimeKa]));
        Write(book, Sections, ["Šifra", "Od", "Do", "Dužina (km)", "Vod", "Izvod", .. EndColumns("Početak", "Kraj")],
            file.Sections.Select(s => (XLCellValue[])[s.Id, s.From, s.To, s.LengthKm, s.Cable, s.Feeder, .. End(s.Start), .. End(s.End)]), Choices("Početak", "Kraj"));
        if (file.Couplers is { } couplers && (form || couplers.Count > 0))
            Write(book, CouplerSheet, ["Šifra", "Od", "Do", "Nazivna struja (A)", .. EndColumns("Aparat")],
                couplers.Select(c => (XLCellValue[])[c.Id, c.From, c.To, c.RatedA, .. Apparatus(c.End)]), Choices("Aparat"));
        if (supply is not null) WriteSupply(book, supply);

        // Written even when it is empty, so that whoever fills the file in sees what it looks like.
        Write(book, LowFeederSheet, ["Stanica", "Izvod", "Naziv", "Osigurač (A)"],
            (file.LowFeeders ?? []).Select(f => (XLCellValue[])[f.Station, f.Id, f.Name, f.FuseA]));
        Write(book, PlantSheet, ["Šifra", "Naziv", "Stanica", "Instalisana snaga (kWp)", "Odobrena snaga (kW)"],
            (file.Plants ?? []).Select(p => (XLCellValue[])[p.Id, p.Name, p.Station, p.Kwp, p.Kw]));
        Write(book, ProtectionSheet, ["Prekidač", "I> (A)", "t> (s)", "I>> (A)", "t>> (s)", "Moć prekidanja (kA)", "I> grupa 2 (A)", "t> grupa 2 (s)", "I>> grupa 2 (A)", "t>> grupa 2 (s)"],
            (file.Protections ?? []).Select(p => (XLCellValue[])[p.Breaker, p.PickupA, p.TimeS, p.HighA, p.HighTimeS, p.BreakingKa, p.PickupA2, p.TimeS2, p.HighA2, p.HighTimeS2]));
        Write(book, RouteSheet, ["Deonica", "Redni broj", "X", "Y"],
            (file.Routes ?? []).Select(r => (XLCellValue[])[r.Section, r.Number, r.X, r.Y]));
        if (form || file.Capacitors is { Count: > 0 })
            Write(book, CapacitorSheet, ["Šifra", "Stanica", "Snaga (kvar)", "Uklopiva"],
                (file.Capacitors ?? []).Select(c => (XLCellValue[])[c.Id, c.Station, c.Kvar, c.Switched is { } on ? Name(YesNo, on) : Blank.Value]), ("Uklopiva", Names(YesNo)));
        if (form || file.Regulators is { Count: > 0 })
            Write(book, RegulatorSheet, ["Šifra", "Deonica", "Ciljni napon (%)", "Opseg (%)", "Položaja na svaku stranu"],
                (file.Regulators ?? []).Select(r => (XLCellValue[])[r.Id, r.Section, r.TargetPercent, r.RangePercent, r.Steps]));
        return Save(book);

        XLCellValue[] Map(double? x, double? y) => map ? [x, y] : [];
        static XLCellValue[] End(SectionEnd e) => e.Kind == SwitchKind.Fixed ? [Blank.Value, Name(Kinds, SwitchKind.Fixed), Blank.Value, Blank.Value] : Apparatus(e);
    }

    private static XLCellValue[] Apparatus(SectionEnd? e) => e is null ? [Blank.Value, Blank.Value, Blank.Value, Blank.Value]
        : [e.Id, e.Kind is { } kind ? Name(Kinds, kind) : Blank.Value, Name(YesNo, e.Remote), Name(Positions, e.Closed)];

    private static string[] EndColumns(params string[] ends) => [.. ends.SelectMany(end => new[] { "oznaka", "aparat", "daljinski", "stanje" }.Select(c => $"{end}: {c}"))];

    private static (string, string)[] Choices(params string[] ends) => [.. ends.SelectMany(end => new[]
        { ($"{end}: aparat", Names(Kinds)), ($"{end}: daljinski", Names(YesNo)), ($"{end}: stanje", Names(Positions)) })];

    private static void WriteSupply(XLWorkbook book, SupplyFile supply)
    {
        Write(book, BusSheet, ["Šifra", "Naziv", "Stanica", "Napon (kV)", "X", "Y", MapX, MapY],
            supply.Buses.Select(b => (XLCellValue[])[b.Id, b.Name, b.Station, b.Kv, b.X, b.Y, b.MapX, b.MapY]));
        Write(book, LineSheet, ["Šifra", "Od", "Do", "R (Ω)", "X (Ω)", "B (µS)", "Dozvoljena struja (A)", .. EndColumns("Početak", "Kraj")],
            supply.Lines.Select(l => (XLCellValue[])[l.Id, l.From, l.To, l.ROhm, l.XOhm, l.BMicroS, l.RatedA, .. Apparatus(l.Start), .. Apparatus(l.End)]),
            Choices("Početak", "Kraj"));
        Write(book, TransformerSheet, ["Šifra", "VN strana", "NN strana", "Snaga (MVA)", "Napon kratkog spoja (%)", "Korak regulacije (%)",
                "Broj položaja", "Ciljni napon (%)", .. EndColumns("VN", "NN")],
            supply.Transformers.Select(t => (XLCellValue[])[t.Id, t.High, t.Low, t.RatedMva, t.UkPercent, t.StepPercent, t.Positions, t.TargetPercent,
                .. Apparatus(t.HighEnd), .. Apparatus(t.LowEnd)]), Choices("VN", "NN"));
        Write(book, InfeedSheet, ["Šifra", "Naziv", "VN sabirnica", "Napon (%)", "Snaga kratkog spoja (MVA)"],
            supply.Infeeds.Select(i => (XLCellValue[])[i.Id, i.Name, i.Bus, i.VoltagePercent, i.ShortCircuitMva]));
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava ova datoteka",
        "Datoteka opisuje mrežu srednjeg napona jedne oblasti, a po želji i mrežu 110 i 35 kV iznad nje. Nazivi listova i kolona moraju da ostanu isti. Redosled kolona nije važan, a dodatne kolone se preskaču.",
        "",
        "Mreža: naziv, nazivni napon i vrsta šeme. „Automatska“ šema se crta iz veza i ne traži koordinate. „Geografska“ koristi koordinate X (istok) i Y (sever), u metrima ili stepenima. „Crtana“ koristi koordinate šeme na kojoj Y raste nadole.",
        "Mapa mreže: geografska šema je već na mapi. Uz automatsku ili crtanu šemu mapa traži kolone „Mapa X“ (istok) i „Mapa Y“ (sever) na listovima Napojne TS i Stanice, za sve redove. Upisuju se u stepenima (WGS 84, na primer 20,46 i 44,81) ili u metrima. Podloga sa ulicama može da se prikaže samo uz stepene.",
        "Napojne TS: po jedan red za svaki transformator koji napaja svoju sekciju sabirnica srednjeg napona. Snaga i napon kratkog spoja su podaci tog transformatora. Prazan „Napon (kV)“ znači napon mreže, a 20 se upisuje za sekciju od 20 kV.",
        "Stanice: transformatorske stanice i čvorišta. Čvorište bez potrošnje, na primer račva na nadzemnom vodu, ima snagu 0 i 0 potrošača. Prazno Cos φ znači 0,95, a prazan tip potrošnje znači Domaćinstva. Stanica dobija napon napojne TS iz koje se napaja.",
        "Vodovi: tipovi kablova i užadi. Otpor i reaktansa su po kilometru i po fazi.",
        "Deonice: kablovi i nadzemni vodovi između dve stanice. Za svaki kraj se upisuje šta stoji između sabirnice i voda: Prekidač, Rastavljač ili Nema.",
        "Trase: tačke u kojima deonica ili VN vod skreće, po jedan red za tačku, od stanice iz kolone „Od“ ka stanici iz kolone „Do“. U kolonu „Deonica“ se upisuje šifra deonice ili VN voda. X i Y su u istim jedinicama kao mesta stanica na mapi. Vod bez trase se na mapi crta kao prava linija. List može da ostane prazan.",
        "Mreža 110 i 35 kV na mapi: VN sabirnica uzima mesto napojne TS koju napaja, a druge sabirnice iste stanice to isto mesto. Stanica bez napojne TS, na primer TS 110/35 kV, dobija mesto kolonama „Mapa X“ i „Mapa Y“ na listu VN sabirnice, u istim jedinicama kao ostala mreža.",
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
        "Zaštita (nije obavezan list): podešenja prekostrujne zaštite. U kolonu „Prekidač“ ide oznaka aparata sa lista Deonice ili Spojna polja, a aparat mora da bude vrste Prekidač. Sve struje su primarne, u amperima. Ako se brzi stepen I>> ne koristi, ostavi prazne obe njegove kolone. Moć prekidanja prekidača može da ostane prazna. Ako relej ima drugu grupu podešenja (obično za napajanje sa rezerve), upiši je u kolone „grupa 2“; inače ih ostavi prazne. Sistem tada kaže kada koju grupu treba uključiti.",
        "Za proračun struja kvara upiši i „Snagu kratkog spoja VN“ na listu Napojne TS, ako mreža 110 i 35 kV nije opisana. Bez nje se računa da je mreža iznad neograničeno jaka, pa su stvarne struje kvara manje od izračunatih. Kratkotrajna struja na listu Vodovi je struja koju vod izdrži jednu sekundu.",
        "",
        "Listovi su popunjeni podacima mreže iz koje je datoteka preuzeta. Obriši ih pre unosa druge mreže.",
    ];
}
