using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Scada;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>Reads and writes the list of signals exchanged with the remote stations.</summary>
public static class ExcelSignals
{
    private const string Settings = "Podešavanja", Connections = "Veze", Signals = "Signali";

    private static (string Text, SignalKind Value)[] Kinds =>
        [.. Enum.GetValues<SignalKind>().Select(k => (Lang.In(Lang.Source, () => FieldMap.Name(k)), k))];
    private static readonly (string Text, bool Value)[] Forms = [("Dvostruka", true), ("Jednostruka", false)];
    private static readonly (string Text, FieldProtocol Value)[] Protocols = [("IEC 104", FieldProtocol.Iec104), ("DNP3", FieldProtocol.Dnp3), ("IEC 61850", FieldProtocol.Iec61850), ("ICCP (TASE.2)", FieldProtocol.Iccp)];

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
        {
            // Both columns may be missing: lists made before DNP3 are IEC 104.
            var protocol = r.Choice("Protokol", Protocols) ?? FieldProtocol.Iec104;
            var master = protocol == FieldProtocol.Dnp3 && r.Text("DNP3 adresa sistema") is not null ? Whole(r, "DNP3 adresa sistema") : 1;
            links.Add(new ScadaConnection(Required(r, "Veza"), r.Text("Adresa uređaja") ?? "", Whole(r, "Port"), r.Index, protocol, master));
        }

        var list = new List<ScadaSignal>();
        foreach (var r in signals.Rows())
        {
            if (r.Text("Vrsta") is null) r.Error("Vrsta", L("nedostaje vrednost"));
            var kind = r.Choice("Vrsta", Kinds);
            var command = kind == SignalKind.Command;
            // Wrong guesses here could operate the wrong way, so a command has to be described completely.
            if (command && r.Text("Komanda") is null) r.Error("Komanda", L("nedostaje vrednost"));
            if (command && r.Text("Izbor pre izvršenja") is null) r.Error("Izbor pre izvršenja", L("nedostaje vrednost"));
            list.Add(new ScadaSignal(Required(r, "Veza"), Whole(r, "Stanica"), Whole(r, "Adresa"), kind ?? SignalKind.Position, Required(r, "Element"),
                r.Choice("Obrnuto", YesNo) ?? false, r.Number("Faktor") ?? 1, r.Choice("Komanda", Forms) ?? true, r.Choice("Izbor pre izvršenja", YesNo) ?? true, r.Index, r.Text("Referenca") ?? r.Text("IEC 61850 referenca")));
        }
        if (settings.Rows().FirstOrDefault() is not { } first)
        {
            messages.Add(new(MessageLevel.Error, Say(Settings), L("Nedostaje red sa vrednostima.")));
            return null;
        }
        return new ScadaConfig(links, list, Whole(first, "Ponovno uključenje (s)"), Whole(first, "Potvrda komande (s)"));

        static string Required(Row r, string column)
        {
            if (r.Text(column) is { } text) return text;
            r.Error(column, L("nedostaje vrednost"));
            return "";
        }

        static int Whole(Row r, string column)
        {
            if (r.Text(column) is null) { r.Error(column, L("nedostaje vrednost")); return 0; }
            if (r.Number(column) is not { } value) return 0;
            if (value == Math.Floor(value) && Math.Abs(value) < int.MaxValue) return (int)value;
            r.Error(column, L("mora da bude ceo broj"));
            return 0;
        }
    }

    public static byte[] Export(ScadaConfig config)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Settings, ["Ponovno uključenje (s)", "Potvrda komande (s)"], [[config.ReclosingSeconds, config.CommandTimeoutSeconds]]);
        Write(book, Connections, ["Veza", "Adresa uređaja", "Port", "Protokol", "DNP3 adresa sistema"],
            config.Connections.Select(c => (XLCellValue[])[c.Name, c.Host, c.Port, Name(Protocols, c.Protocol), c.Dnp3 ? c.MasterAddress : Blank.Value]),
            ("Protokol", Names(Protocols)));
        Write(book, Signals, ["Veza", "Stanica", "Adresa", "Vrsta", "Element", "Obrnuto", "Faktor", "Komanda", "Izbor pre izvršenja", "Referenca"],
            config.Signals.Select(s =>
            {
                var command = s.Kind == SignalKind.Command;
                var measured = s.Kind.IsMeasured();
                return (XLCellValue[])[s.Connection, s.Station, s.Address, Name(Kinds, s.Kind), s.Element,
                    measured ? Blank.Value : Name(YesNo, s.Inverted), measured ? s.Factor : Blank.Value,
                    command ? Name(Forms, s.Double) : Blank.Value, command ? Name(YesNo, s.Select) : Blank.Value, s.Reference is { } reference ? reference : Blank.Value];
            }),
            ("Vrsta", Names(Kinds)), ("Obrnuto", Names(YesNo)), ("Komanda", Names(Forms)), ("Izbor pre izvršenja", Names(YesNo)));
        return Save(book);
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava spisak signala",
        "Spisak povezuje adrese u daljinskim stanicama sa aparatima u mreži. Protokol je IEC 60870-5-104, DNP3 (IEEE 1815), IEC 61850 (MMS) ili ICCP (TASE.2) sa centrom operatora prenosnog sistema, preko TCP-a, po vezi. Nazivi listova i kolona moraju da ostanu isti.",
        "",
        "Podešavanja: „Ponovno uključenje“ je vreme u sekundama koje se čeka posle ispada prekidača, da bi zaštita završila automatsko ponovno uključenje. Tek posle toga kvar se smatra trajnim. Upiši vreme duže od celog ciklusa. „Potvrda komande“ je rok u kome posle komande mora da stigne novi položaj.",
        "Veze: po jedan red za svaki uređaj sa kojim se sistem povezuje. Adresa uređaja je IP adresa ili ime na mreži. Uobičajeni port je 2404 za IEC 104, 20000 za DNP3, a 102 za IEC 61850 i ICCP. Prazan „Protokol“ znači IEC 104.",
        "DNP3: „DNP3 adresa sistema“ je adresa ovog sistema na vezi (prazno je 1), „Stanica“ je adresa daljinske stanice (outstation), a „Adresa“ je indeks tačke. Binarni i analogni ulazi imaju odvojene indekse, pa isti broj može da bude i položaj i merenje. Sistem traži sve vrednosti (klasa 0) posle povezivanja i na svakih 15 minuta, promene (klase 1 do 3) na svake 2 sekunde, i prima nepozvane odgovore. Komanda je CROB: dvostruka je impuls isključi/uključi (trip/close), jednostruka je zadržano uključeno/isključeno (latch on/off).",
        "IEC 61850: svaki signal ima referencu u koloni „Referenca“, a „Stanica“ i „Adresa“ su samo brojevi po kojima ga sistem razlikuje (adresa jedinstvena u vezi). Za položaj se upisuje ceo objekat, npr. IED1LD0/XCBR1.Pos, pa sistem uzima stanje, kvalitet i vreme; može i samo atribut, npr. IED1LD0/XCBR1.Pos.stVal. Merenje je npr. IED1LD0/MMXU1.TotW.mag.f; funkcionalno ograničenje je ST, a MX za mag i cVal, osim ako se upiše na kraju, npr. [MX]. Komanda je upravljivi objekat, npr. IED1LD0/CSWI1.Pos: sistem upisuje Oper, a sa izborom pre izvršenja prvo čita SBO (normalna sigurnost). Vrednosti se čitaju na svake 2 sekunde; izveštaji (reports) i pojačana sigurnost komandi se još ne koriste.",
        "ICCP (TASE.2): veza sa centrom operatora prenosnog sistema, za stanje mreže 110 i 35 kV i merenja na mestima predaje. U „Referencu“ ide ime tačke iz bilateralne tabele: „Tabela/Ime“ za tačku te tabele, ili samo „Ime“ za tačku koju vide svi. Prihvataju se Data_Real, Data_State i Data_Discrete, i sa kvalitetom i vremenom. Vrednosti se čitaju na svake 2 sekunde. Preko ICCP veze sistem ne šalje komande.",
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
