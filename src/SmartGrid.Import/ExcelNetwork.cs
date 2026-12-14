using ClosedXML.Excel;
using SmartGrid.Core;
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
        if (general is null || sources is null || stations is null || cables is null || sections is null) return null;

        var first = general.Rows().FirstOrDefault();
        return new NetworkFile(
            first?.Text("Naziv"), first?.Number("Napon (kV)"), first?.Choice("Šema", Diagrams) ?? DiagramKind.Automatic,
            [.. sources.Rows().Select(r => new SourceRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Snaga (MVA)"),
                r.Number("Napon kratkog spoja (%)"), r.Number("X"), r.Number("Y")))],
            [.. stations.Rows().Select(r => new StationRow(r.Index, r.Text("Šifra"), r.Text("Naziv"), r.Number("Vršna snaga (kW)"),
                r.Number("Cos φ") ?? 0.95, r.Number("Potrošača"), r.Choice("Tip potrošnje", Profiles) ?? LoadProfile.Residential,
                r.Number("Solarna snaga (kWp)") ?? 0, r.Number("X"), r.Number("Y")))],
            [.. cables.Rows().Select(r => new CableRow(r.Index, r.Text("Naziv"), r.Number("R (Ω/km)"), r.Number("X (Ω/km)"),
                r.Number("Dozvoljena struja (A)")))],
            [.. sections.Rows().Select(r => new SectionRow(r.Index, r.Text("Šifra"), r.Text("Od"), r.Text("Do"), r.Number("Dužina (km)"),
                r.Text("Vod"), r.Text("Izvod"), End(r, "Početak"), End(r, "Kraj")))]);

        static SectionEnd End(Row r, string end) => new(r.Text($"{end}: oznaka"), r.Choice($"{end}: aparat", Kinds),
            r.Choice($"{end}: daljinski", YesNo) ?? false, r.Choice($"{end}: stanje", Positions) ?? true);
    }

    // ---- writing -----------------------------------------------------------------------------

    public static byte[] Export(GridModel model)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);

        var coordinates = model.Diagram != DiagramKind.Automatic;
        XLCellValue At(double value) => coordinates ? value : Blank.Value;

        Write(book, General, ["Naziv", "Napon (kV)", "Šema"], [[model.Name, model.NominalKv, Name(Diagrams, model.Diagram)]],
            ("Šema", Names(Diagrams)));
        Write(book, Sources, ["Šifra", "Naziv", "Snaga (MVA)", "Napon kratkog spoja (%)", "X", "Y"],
            model.Substations.Select(s => (XLCellValue[])[model.Buses[s.Bus].Id, s.Name, s.RatedMva, s.ShortCircuitPercent,
                At(model.Buses[s.Bus].X), At(model.Buses[s.Bus].Y)]));
        Write(book, Stations, ["Šifra", "Naziv", "Vršna snaga (kW)", "Cos φ", "Potrošača", "Tip potrošnje", "Solarna snaga (kWp)", "X", "Y"],
            model.Buses.Where(b => !b.IsSource).Select(b => (XLCellValue[])[b.Id, b.Name, b.PeakKw, b.PowerFactor, b.Customers,
                Name(Profiles, b.Profile), b.PvKwp, At(b.X), At(b.Y)]), ("Tip potrošnje", Names(Profiles)));
        Write(book, Cables, ["Naziv", "R (Ω/km)", "X (Ω/km)", "Dozvoljena struja (A)"],
            model.Branches.Select(b => b.Cable).Distinct().Select(c => (XLCellValue[])[c.Name, c.ROhmPerKm, c.XOhmPerKm, c.AmpacityA]));

        var feeders = model.Feeders.GroupBy(f => model.Switches[f.HeadSwitch].Branch).ToDictionary(g => g.Key, g => g.ToList());
        Write(book, Sections, ["Šifra", "Od", "Do", "Dužina (km)", "Vod", "Izvod",
                "Početak: oznaka", "Početak: aparat", "Početak: daljinski", "Početak: stanje",
                "Kraj: oznaka", "Kraj: aparat", "Kraj: daljinski", "Kraj: stanje"],
            model.Branches.Select(b => (XLCellValue[])[b.Id, model.Buses[b.From].Id, model.Buses[b.To].Id, b.LengthKm, b.Cable.Name,
                // A line between two substations is a feeder of both; the import names it after the section.
                feeders.TryGetValue(b.Index, out var f) && f.Count == 1 ? f[0].Id : Blank.Value, .. End(b.SwitchFrom), .. End(b.SwitchTo)]),
            ("Početak: aparat", Names(Kinds)), ("Početak: daljinski", Names(YesNo)), ("Početak: stanje", Names(Positions)),
            ("Kraj: aparat", Names(Kinds)), ("Kraj: daljinski", Names(YesNo)), ("Kraj: stanje", Names(Positions)));

        return Save(book);

        XLCellValue[] End(int sw)
        {
            var s = model.Switches[sw];
            return s.IsOperable
                ? [s.Id, Name(Kinds, s.Kind), Name(YesNo, s.Remote), Name(Positions, s.NormallyClosed)]
                : [Blank.Value, Name(Kinds, s.Kind), Blank.Value, Blank.Value];
        }
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava ova datoteka",
        "Jedna datoteka opisuje mrežu jednog naponskog nivoa (10 ili 20 kV). Nazivi listova i kolona moraju da ostanu isti. Redosled kolona nije važan, a dodatne kolone se preskaču.",
        "",
        "Mreža: naziv, nazivni napon i vrsta šeme. „Automatska“ šema se crta iz veza i ne traži koordinate. „Geografska“ koristi koordinate X (istok) i Y (sever), u metrima ili stepenima. „Crtana“ koristi koordinate šeme na kojoj Y raste nadole.",
        "Napojne TS: po jedan red za svaku sabirnicu srednjeg napona koja ima svoje napajanje. Snaga i napon kratkog spoja su podaci transformatora.",
        "Stanice: transformatorske stanice i čvorišta. Čvorište bez potrošnje, na primer račva na nadzemnom vodu, ima snagu 0 i 0 potrošača. Prazno Cos φ znači 0,95, a prazan tip potrošnje znači Domaćinstva.",
        "Vodovi: tipovi kablova i užadi. Otpor i reaktansa su po kilometru i po fazi.",
        "Deonice: kablovi i nadzemni vodovi između dve stanice. Za svaki kraj se upisuje šta stoji između sabirnice i voda: Prekidač, Rastavljač ili Nema.",
        "Početak je kraj kod stanice iz kolone „Od“, a Kraj je kod stanice iz kolone „Do“. Prazno „daljinski“ znači Ne, a prazno „stanje“ znači Uključen.",
        "Stanje je osnovno uklopno stanje. Mreža u njemu mora da bude bez petlji i bez paralelnog rada dve napojne TS.",
        "Deonica koja polazi iz napojne TS je izvod i na tom kraju mora da ima prekidač. U kolonu „Izvod“ se upisuje njegov naziv.",
        "Oznaka aparata mora da bude jedinstvena. Ako je prazna, pravi se od šifara stanica. Po oznaci se pri sledećem uvozu prepoznaje isti aparat, pa je ne menjaj bez potrebe.",
        "",
        "Listovi su popunjeni podacima mreže iz koje je datoteka preuzeta. Obriši ih pre unosa druge mreže.",
    ];
}
