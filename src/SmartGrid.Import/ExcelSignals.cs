using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Scada;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>Reads and writes the list of signals exchanged with the remote stations.</summary>
public static class ExcelSignals
{
    private const string Settings = "Podešavanja", Connections = "Veze", Signals = "Signali";

    private static readonly (string Text, SignalKind Value)[] Kinds =
        [.. Enum.GetValues<SignalKind>().Select(k => (FieldMap.Name(k), k))];
    private static readonly (string Text, bool Value)[] Forms = [("Dvostruka", true), ("Jednostruka", false)];

    public static (ScadaConfig? Config, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var config = Open(stream, messages, Read);
        return (messages.Any(m => m.Level == MessageLevel.Error) ? null : config, messages);
    }

    private static ScadaConfig? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        var settings = Table.Open(book, Settings, messages, "Ponovno uključenje (s)", "Potvrda komande (s)");
        var connections = Table.Open(book, Connections, messages, "Veza", "Adresa uređaja", "Port");
        var signals = Table.Open(book, Signals, messages, "Veza", "Stanica", "Adresa", "Vrsta", "Element", "Komanda", "Izbor pre izvršenja");
        if (settings is null || connections is null || signals is null) return null;

        var links = new List<ScadaConnection>();
        foreach (var r in connections.Rows())
            links.Add(new ScadaConnection(Required(r, "Veza"), r.Text("Adresa uređaja") ?? "", Whole(r, "Port"), r.Index));

        var list = new List<ScadaSignal>();
        foreach (var r in signals.Rows())
        {
            if (r.Text("Vrsta") is null) r.Error("Vrsta", "nedostaje vrednost");
            var kind = r.Choice("Vrsta", Kinds);
            var command = kind == SignalKind.Command;
            // Wrong guesses here could operate the wrong way, so a command has to be described completely.
            if (command && r.Text("Komanda") is null) r.Error("Komanda", "nedostaje vrednost");
            if (command && r.Text("Izbor pre izvršenja") is null) r.Error("Izbor pre izvršenja", "nedostaje vrednost");
            list.Add(new ScadaSignal(Required(r, "Veza"), Whole(r, "Stanica"), Whole(r, "Adresa"), kind ?? SignalKind.Position, Required(r, "Element"),
                r.Choice("Obrnuto", YesNo) ?? false, r.Number("Faktor") ?? 1, r.Choice("Komanda", Forms) ?? true, r.Choice("Izbor pre izvršenja", YesNo) ?? true, r.Index));
        }
        if (settings.Rows().FirstOrDefault() is not { } first)
        {
            messages.Add(new(MessageLevel.Error, Settings, "Nedostaje red sa vrednostima."));
            return null;
        }
        return new ScadaConfig(links, list, Whole(first, "Ponovno uključenje (s)"), Whole(first, "Potvrda komande (s)"));

        static string Required(Row r, string column)
        {
            if (r.Text(column) is { } text) return text;
            r.Error(column, "nedostaje vrednost");
            return "";
        }

        static int Whole(Row r, string column)
        {
            if (r.Text(column) is null) { r.Error(column, "nedostaje vrednost"); return 0; }
            if (r.Number(column) is not { } value) return 0;
            if (value == Math.Floor(value) && Math.Abs(value) < int.MaxValue) return (int)value;
            r.Error(column, "mora da bude ceo broj");
            return 0;
        }
    }

    public static byte[] Export(ScadaConfig config)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Settings, ["Ponovno uključenje (s)", "Potvrda komande (s)"], [[config.ReclosingSeconds, config.CommandTimeoutSeconds]]);
        Write(book, Connections, ["Veza", "Adresa uređaja", "Port"], config.Connections.Select(c => (XLCellValue[])[c.Name, c.Host, c.Port]));
        Write(book, Signals, ["Veza", "Stanica", "Adresa", "Vrsta", "Element", "Obrnuto", "Faktor", "Komanda", "Izbor pre izvršenja"],
            config.Signals.Select(s =>
            {
                var command = s.Kind == SignalKind.Command;
                var measured = s.Kind.IsMeasured();
                return (XLCellValue[])[s.Connection, s.Station, s.Address, Name(Kinds, s.Kind), s.Element,
                    measured ? Blank.Value : Name(YesNo, s.Inverted), measured ? s.Factor : Blank.Value,
                    command ? Name(Forms, s.Double) : Blank.Value, command ? Name(YesNo, s.Select) : Blank.Value];
            }),
            ("Vrsta", Names(Kinds)), ("Obrnuto", Names(YesNo)), ("Komanda", Names(Forms)), ("Izbor pre izvršenja", Names(YesNo)));
        return Save(book);
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava spisak signala",
        "Spisak povezuje adrese u daljinskim stanicama sa aparatima u mreži. Protokol je IEC 60870-5-104. Nazivi listova i kolona moraju da ostanu isti.",
        "",
        "Podešavanja: „Ponovno uključenje“ je vreme u sekundama koje se čeka posle ispada prekidača, da bi zaštita završila automatsko ponovno uključenje. Tek posle toga kvar se smatra trajnim. Upiši vreme duže od celog ciklusa. „Potvrda komande“ je rok u kome posle komande mora da stigne novi položaj.",
        "Veze: po jedan red za svaki uređaj sa kojim se sistem povezuje. Adresa uređaja je IP adresa ili ime na mreži, a uobičajeni port je 2404.",
        "Signali: „Stanica“ je zajednička adresa (common address), a „Adresa“ je adresa informacionog objekta (IOA), upisana kao jedan broj.",
        "",
        "Vrste signala i šta se upisuje u kolonu „Element“:",
        "Položaj: oznaka aparata. Prihvata se jednostruki i dvostruki signal.",
        "Komanda: oznaka aparata. Obavezno upiši da li je jednostruka ili dvostruka i da li uređaj traži izbor pre izvršenja. Aparat sa komandom mora da ima i položaj.",
        "Zaštita: oznaka prekidača. Signal da je prekidač isključila zaštita. Bez njega se ručno isključenje i kvar ne razlikuju, pa se kvar ne prepoznaje.",
        "Indikator kvara: oznaka aparata. Signal da je kroz aparat prošla struja kvara.",
        "Struja: šifra deonice, u A. Snaga: naziv izvoda, u kW, pozitivna kada energija ide iz napojne TS. Napon: šifra stanice ili napojne TS, u kV.",
        "Mreža 110 i 35 kV koristi iste vrste. Položaj, Komanda i Zaštita: oznaka aparata iz te mreže. Napon: šifra VN sabirnice. Struja i Snaga: šifra voda, transformatora, spojnog polja ili napojne TS, izmereno na strani sabirnice „Od“ odnosno na VN strani. Snaga je pozitivna kada energija ide od te sabirnice.",
        "Snaga elektrane: šifra elektrane, u kW, pozitivna kada elektrana predaje energiju u mrežu.",
        "",
        "Obrnuto „Da“ znači da vrednost 0 označava uključen aparat ili aktivan signal. Primljeno merenje se množi faktorom, a prazan faktor znači 1.",
        "Aparat koji je u mreži daljinski, a ovde nema komandu, sistem vodi kao ručni. Za aparat mreže 110 i 35 kV koji nema položaj u spisku važi položaj koji upiše dispečer.",
    ];
}
