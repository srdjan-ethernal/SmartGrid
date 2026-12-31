using ClosedXML.Excel;
using SmartGrid.Core;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <param name="Row">Where it is in the file, for messages.</param>
public sealed record DemandLine(int Row, string Feeder, LoadDay Day);

/// <summary>What has been measured before the system was there.</summary>
public sealed record DemandFile(IReadOnlyList<DemandLine> Days, IReadOnlyDictionary<DateOnly, double> Temperatures);

/// <summary>Reads and writes the demand of feeders by the hour and the average temperature by the day.</summary>
public static class ExcelDemand
{
    public const double MinCelsius = -40, MaxCelsius = 50;
    private const double MostKw = 100_000;
    private const string Load = "Potrošnja", Weather = "Temperatura", Celsius = "Srednja temperatura (°C)";

    private static readonly string[] Hours = [.. Enumerable.Range(0, 24).Select(h => $"Sat {h}")];

    public static (DemandFile? File, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var file = Open(stream, messages, Read);
        return (messages.Any(m => m.Level == MessageLevel.Error) ? null : file, messages);
    }

    private static DemandFile? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (!Table.Exists(book, Load) && !Table.Exists(book, Weather))
        {
            messages.Add(new(MessageLevel.Error, L("Datoteka"), L($"Potreban je list „{Say(Load)}“, list „{Say(Weather)}“ ili oba.")));
            return null;
        }
        var (lines, seen) = (new List<DemandLine>(), new Dictionary<(string, DateOnly), int>());
        foreach (var r in Table.Optional(book, Load, messages, ["Izvod", "Dan", .. Hours])?.Rows() ?? [])
        {
            var feeder = r.Text("Izvod");
            if (feeder is null) r.Error("Izvod", L("nedostaje vrednost"));
            if (Day(r) is not { } day) continue;
            var kw = new double?[24];
            for (var h = 0; h < 24; h++)
                if (r.Number(Hours[h]) is { } value)
                {
                    if (value is < 0 or > MostKw) r.Error(Hours[h], L($"{value:0.#} kW nije moguća potrošnja. Dozvoljeno je od 0 do {MostKw:N0}"));
                    else kw[h] = value;
                }
            if (feeder is null || kw.All(v => v is null)) continue;
            if (!seen.TryAdd((feeder.ToUpperInvariant(), day), r.Index)) r.Error("Dan", L($"izvod {feeder} već ima {ShowDay(day)} u redu {seen[(feeder.ToUpperInvariant(), day)]}"));
            else lines.Add(new(r.Index, feeder, new(day, kw)));
        }
        var temperatures = new Dictionary<DateOnly, double>();
        foreach (var r in Table.Optional(book, Weather, messages, "Dan", Celsius)?.Rows() ?? [])
        {
            if (Day(r) is not { } day || r.Number(Celsius) is not { } value) continue;
            if (value is < MinCelsius or > MaxCelsius) r.Error(Celsius, L($"{value:0.#} nije moguća temperatura"));
            else if (!temperatures.TryAdd(day, value)) r.Error("Dan", L($"{ShowDay(day)} je već upisan"));
        }
        if (lines.Count == 0 && temperatures.Count == 0) messages.Add(new(MessageLevel.Error, L("Datoteka"), L("Nema nijednog reda sa podacima.")));
        return new(lines, temperatures);

        static DateOnly? Day(Row r)
        {
            if (r.Date("Dan") is { } day) return day;
            if (r.Text("Dan") is null) r.Error("Dan", L("nedostaje vrednost"));
            return null;
        }
    }

    public static byte[] Export(DemandFile file)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Load, ["Izvod", "Dan", .. Hours], file.Days.Select(l => (XLCellValue[])
            [l.Feeder, l.Day.Day.ToDateTime(default), .. l.Day.Kw.Select(v => v is { } kw ? (XLCellValue)kw : Blank.Value)]));
        Write(book, Weather, ["Dan", Celsius], file.Temperatures.OrderBy(t => t.Key).Select(t => (XLCellValue[])[t.Key.ToDateTime(default), t.Value]));
        book.Worksheet(Workbooks.SheetName(Load)).Column(2).Style.DateFormat.Format = book.Worksheet(Workbooks.SheetName(Weather)).Column(1).Style.DateFormat.Format = "dd.mm.yyyy.";
        return Save(book);
    }

    private static string[] Guide =>
    [
        "Kako se popunjavaju merenja i temperatura",
        "Dovoljan je i samo jedan od dva lista. Nazivi lista i kolona moraju da ostanu isti.",
        "",
        "Potrošnja: jedan red je jedan izvod u jednom danu. Izvod je šifra iz aktivne mreže.",
        "Sat 0 do Sat 23: prosečna snaga u kW u tom satu. Sat 13 je vreme od 13 do 14 h. Nepoznat sat ostavi prazan, nemoj da upisuješ nulu.",
        "Upisuje se potrošnja izvoda u osnovnom stanju mreže. Dane kada je izvod napajao i deo drugog izvoda izostavi.",
        "Ako na izvodu ima elektrana, dodaj ono što su one dale. Merenje na početku izvoda pokazuje samo razliku.",
        "Sate koje je sistem sam izmerio uvoz ne menja, samo dopunjuje one koji nedostaju. Ranije uvezene dane zamenjuje.",
        "",
        "Temperatura: srednja temperatura dana za područje. Za dane koji dolaze upiši prognozu, pa je posle zameni izmerenom.",
        "",
        L($"Za prognozu je potrebno najmanje {FeederForecast.MinDays + FeederForecast.MinChecked} dana. Koristi se poslednjih {FeederForecast.Window} dana."),
    ];
}
