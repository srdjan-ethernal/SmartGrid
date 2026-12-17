using System.IO.Compression;
using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Import;

/// <summary>
/// What a utility gets before the first trial: the list of the data that is needed, empty forms, and the same forms filled in
/// for an invented network. The examples belong together, so they also show how the files refer to each other.
/// </summary>
public static class DataForms
{
    public const string ListName = "Spisak potrebnih podataka.docx", Forms = "Obrasci", Examples = "Popunjeni primeri (izmišljeni podaci)";

    private static string FileName(DataKind kind) => kind switch
    {
        DataKind.Network => "1 Mreža.xlsx",
        DataKind.Signals => "2 Signali.xlsx",
        DataKind.State => "3 Stanje aparata.xlsx",
        DataKind.MeteringPoints => "4 Merna mesta.xlsx",
        DataKind.Demand => "5 Merenja potrošnje.xlsx",
        _ => "6 Oprema.xlsx",
    };

    public static byte[] Zip()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, content) in Files())
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(content);
            }
        return stream.ToArray();
    }

    /// <summary>Paths with / as in an archive.</summary>
    public static IEnumerable<(string Path, byte[] Content)> Files() =>
    [
        (ListName, List()),
        .. Empty().Select(f => ($"{Forms}/{FileName(f.Kind)}", f.Content)),
        .. Filled().Select(f => ($"{Examples}/{FileName(f.Kind)}", f.Content)),
    ];

    private static IEnumerable<(DataKind Kind, byte[] Content)> Empty() =>
    [
        (DataKind.Network, ExcelNetwork.Form()),
        (DataKind.Signals, ExcelSignals.Export(new([], [], 5))),
        (DataKind.State, ExternalStateFile.Export([])),
        (DataKind.MeteringPoints, ExcelMeteringPoints.Export([])),
        (DataKind.Demand, ExcelDemand.Export(new([], new Dictionary<DateOnly, double>()))),
        (DataKind.Assets, ExcelAssets.Export([])),
    ];

    // ---- examples ------------------------------------------------------------------------------------

    private static readonly DateOnly Start = new(2026, 9, 1);

    internal static IEnumerable<(DataKind Kind, byte[] Content)> Filled()
    {
        var network = ExcelNetwork.Export(SampleGrid.CreateForTrial());
        yield return (DataKind.Network, network);
        // The file does not keep every name of the original, and the other files have to agree with the file.
        var model = ExcelNetwork.Import(new MemoryStream(network), "").Model!;
        var signals = ScadaConfig.Propose(model);
        // Addresses that are reserved for documentation, so they cannot belong to anybody.
        yield return (DataKind.Signals, ExcelSignals.Export(signals with { Connections = [.. signals.Connections.Select((c, i) => c with { Host = $"192.0.2.{i + 11}" })] }));
        yield return (DataKind.State, ExternalStateFile.Export(model, [.. model.NormalState(), .. model.Supply!.NormalState()], Start.ToDateTime(new(8, 0))));
        yield return (DataKind.MeteringPoints, ExcelMeteringPoints.Export(Points(model)));
        yield return (DataKind.Demand, ExcelDemand.Export(Demand(model)));
        yield return (DataKind.Assets, ExcelAssets.Export(AssetRules.FromNetwork(model).Select((a, i) => new AssetLine(0, $"INV-{i + 1:0000}", a.Kind, AssetStatus.InService, a.Name, a.Element, null,
            null, a.Type, null, 1985 + i * 7 % 38, null, null, a.RatedValue, a.LengthKm, null, null, null))));
    }

    private static IEnumerable<MeteringLine> Points(GridModel model)
    {
        var low = model.LowFeeders.ToLookup(f => f.Station, f => f.Id);
        var number = 0;
        foreach (var bus in model.Buses)
        {
            var feeders = low[bus.Id].ToList();
            for (var i = 0; i < bus.Customers; i++) yield return new(0, $"{70000000 + ++number}", bus.Id, feeders.Count == 0 ? "" : feeders[i % feeders.Count]);
        }
    }

    private static DemandFile Demand(GridModel model)
    {
        const int days = 35;
        var trace = Topology.Trace(model, model.NormalState());
        double Celsius(DateOnly day) => Math.Round(19 - 0.15 * (day.DayNumber - Start.DayNumber) + 3 * Math.Sin(day.DayNumber * 1.7), 1);
        var dates = Enumerable.Range(0, days).Select(Start.AddDays).ToList();
        return new(
        [
            .. from feeder in model.Feeders
               from day in dates
               select new DemandLine(0, feeder.Id, new(day, [.. Enumerable.Range(0, 24).Select(hour => Kw(feeder, day, hour))]))
        ], dates.ToDictionary(d => d, Celsius));

        double? Kw(Feeder feeder, DateOnly day, int hour) => Math.Round((0.85 - 0.005 * (Celsius(day) - 15)) *
            model.Buses.Where(b => trace.NodeFeeder[b.Index] == feeder.Index).Sum(b => b.PeakKw * Core.Demand.Factor(b.Profile, day.ToDateTime(new(hour, 30)))));
    }

    // ---- the list ------------------------------------------------------------------------------------

    private static byte[] List() => new WordDocument()
        .Title("Spisak potrebnih podataka", "Smart Grid DMS, proba na jednoj oblasti")
        .Paragraph("Ovaj spisak kaže šta distribucija priprema za probu, u kom obliku i čemu služi. Proba može da počne čim je mreža opisana bez grešaka. Ostali podaci se dodaju redom, i svaki otključava još jednu mogućnost.")
        .Paragraph("U fascikli „Obrasci“ su prazne datoteke, a u fascikli „Popunjeni primeri“ iste datoteke popunjene za izmišljenu mrežu. Svaki obrazac na prvom listu ima uputstvo.")

        .Heading("Šta je potrebno")
        .Table(["Podaci", "Kada", "Šta omogućava", "Gde se obično nalazi"],
        [
            ["1. Mreža srednjeg napona", "Obavezno, prvo", "Šema, uklopno stanje, proračun, plan manipulacija", "Tehnička baza ili GIS, jednopolne šeme, postojeći SCADA sistem"],
            ["2. Spisak signala", "Pre povezivanja sa opremom", "Nadzor, prepoznavanje ispada i mesta kvara", "Projekat daljinskog upravljanja, podešavanja centra"],
            ["3. Stanje aparata iz postojećeg sistema", "Pre probnog rada", "Svakodnevno poređenje dva sistema", "Izvoz iz postojećeg SCADA sistema"],
            ["4. Merna mesta", "Može i kasnije", "Prijave i prekidi po potrošaču", "Obračun električne energije"],
            ["5. Merenja potrošnje i temperatura", "Može i kasnije", "Prognoza potrošnje", "Arhiva merenja, meteorološki podaci"],
            ["6. Oprema", "Može i kasnije", "Starost, pregledi i rizik opreme", "Osnovna sredstva, tehnička baza"],
        ], 24, 18, 32, 26)
        .Paragraph("Kolona „Gde se obično nalazi“ je naša pretpostavka. Za svaki red upišite osobu koja ga priprema.")

        .Heading("1. Mreža")
        .Paragraph("Ako vaš sistem može da izveze CIM (CGMES ili CIM za distribuciju), pošaljite taj izvoz i ne popunjavajte obrazac. Ako ne može, popunite obrazac.")
        .Table(["Podatak", "Koliko je važan", "Šta ako ga nema"],
        [
            ["Šifre stanica i oznake aparata", "Neophodno. Iste kao u postojećem sistemu.", "Signali i poređenje ne mogu da se povežu sa mrežom."],
            ["Veze: koja deonica spaja koje stanice", "Neophodno", "Mreža ne može da se uveze."],
            ["Uklopno stanje: koji je aparat u osnovnom stanju isključen", "Neophodno", "Izvodi se računaju pogrešno ili se pojavljuju petlje."],
            ["Dužina deonice i tip voda (R, X, dozvoljena struja)", "Neophodno za proračun", "Naponi i opterećenja nisu merodavni."],
            ["Vršna snaga i broj potrošača po stanici", "Neophodno za proračun i prekide", "Opterećenja i broj potrošača bez napona nisu merodavni."],
            ["Koji su aparati daljinski", "Neophodno za plan manipulacija", "Sve manipulacije se planiraju kao ručne."],
            ["Napojna mreža 110 i 35 kV", "Poželjno", "Za napojne stanice se smatra da uvek imaju napon."],
            ["Podešenja zaštite i snaga kratkog spoja", "Poželjno", "Struje kvara i osetljivost zaštite se ne proveravaju."],
            ["Elektrane i izvodi 0,4 kV", "Poželjno", "Elektrane se ne vide u proračunu, a prijave se vezuju samo za stanicu."],
        ], 40, 28, 32)
        .Paragraph("Nepoznat podatak nemojte zamenjivati izmišljenim. Ostavite polje prazno i javite nam, jer se iz izmišljenog podatka dobija pogrešan rezultat koji izgleda tačno. Provera takve zamene pokušava da prepozna, ali ne može uvek.")

        .Heading("2. Signali")
        .List(
        [
            "Protokol je IEC 60870-5-104. Za svaki uređaj je potrebna adresa na mreži, a za svaki signal zajednička adresa i adresa objekta.",
            "Za početak su najvažniji položaj i signal zaštite za prekidače izvoda, pa položaji ostalih daljinskih aparata.",
            "Komande mogu da budu u spisku, ali se u probi ne šalju: sistem radi samo kao nadzor.",
            "Predlog spiska za vašu mrežu sistem može sam da napravi kada je mreža uvezena. Tada se upisuju samo adrese.",
        ])

        .Heading("3. Stanje aparata")
        .Paragraph("Izvoz iz postojećeg sistema sa oznakom i položajem svakog aparata, kao Excel ili CSV. Treba da može da se ponovi kad god zatreba, jer se u probnom radu poredi svakog dana.")

        .Heading("4. Merna mesta")
        .Paragraph("Samo broj mernog mesta i šifra stanice. Imena, adrese i druge lične podatke nemojte slati. Sistemu nisu potrebni.")

        .Heading("5. Merenja potrošnje")
        .Paragraph($"Prosečna snaga svakog izvoda po satu i srednja temperatura dana, za najmanje {FeederForecast.MinDays + FeederForecast.MinChecked} dana. Korisno je do {FeederForecast.Window} dana.")

        .Heading("6. Oprema")
        .Paragraph("Spisak transformatora, vodova, aparata i stanica sa inventarskim brojem i elementom mreže na kome se nalazi.")

        .Heading("Šta je potrebno osim podataka")
        .List(
        [
            "Računar za probu sa 64-bitnim Windowsom i pravom da se na njemu pokrene program. Veličina zavisi od oblasti, a predlog je u planu probe.",
            "Pristup opremi samo za čitanje, odobren od onih koji kod vas vode bezbednost i upravljanje.",
            "Spisak ljudi koji će raditi u probi i njihova uloga: administrator, dispečer, ekipa, posmatrač.",
            "Jedna osoba za podatke, jedna za opremu i jedna za računar i mrežu.",
        ])

        .Heading("Kako se podaci predaju i proveravaju")
        .List(
        [
            "Sve datoteke stavite u jednu fasciklu. Nazivi datoteka nisu važni, a nazivi listova i kolona moraju da ostanu isti.",
            "Provera može da se uradi kod vas, bez slanja podataka: na komandnoj liniji SmartGrid.Web.exe --proveri-podatke i putanja do fascikle. Ne treba joj baza ni internet.",
            "Provera pravi izveštaj u Wordu i Excelu: šta može da se isproba, šta nedostaje i šta treba ispraviti.",
            "Podaci o mreži su osetljivi. Ako se šalju, dogovorite zaštićen način. Nemojte ih slati običnom elektronskom poštom.",
            "Lozinke, ključeve i pristupne podatke nemojte upisivati ni u jednu od ovih datoteka.",
        ])
        .Save();
}
