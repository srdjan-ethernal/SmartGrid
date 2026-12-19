using ClosedXML.Excel;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>The thermal data of one transformer from its factory test report (heat run, IEC 60076-2 and 60076-7).</summary>
/// <param name="OilHours">Time constant of the oil, in hours.</param>
public sealed record TransformerLine(int Row, string Station, double? RatedKva, double OilRise, double LossRatio, double OilExponent, double WindingExponent,
    double HotSpotGradient, double OilHours, string Report = "");

/// <summary>Reads and writes the thermal data of transformers, one row for each station or substation.</summary>
public static class ExcelTransformers
{
    private const string Sheet = "Transformatori";
    public const string Station = "Stanica", Rated = "Snaga (kVA)", OilRise = "Porast ulja (K)", LossRatio = "Odnos gubitaka R",
        OilExponent = "Eksponent ulja x", WindingExponent = "Eksponent namotaja y", Gradient = "Gradijent najtoplije tačke (K)",
        OilHours = "Vremenska konstanta ulja (h)", Report = "Izveštaj";
    public const int MaxReport = 200;

    public static (IReadOnlyList<TransformerLine>? Lines, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var read = Open(stream, messages, Read);
        return messages.Any(m => m.Level == MessageLevel.Error) || read is null ? (null, messages) : (read, messages);
    }

    private static List<TransformerLine>? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (Table.Open(book, Sheet, messages, Station, OilRise, LossRatio, OilExponent, WindingExponent, Gradient, OilHours) is not { } table) return null;
        var result = new List<TransformerLine>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in table.Rows())
        {
            var station = r.Text(Station);
            if (station is null) r.Error(Station, L("nedostaje vrednost"));
            else if (!seen.TryAdd(station, r.Index)) r.Error(Station, L($"„{station}“ već postoji u redu {seen[station]}"));
            double? Need(string column)
            {
                var value = r.Number(column);
                if (value is null && r.Text(column) is null) r.Error(column, L("nedostaje vrednost"));
                return value;
            }
            var (rise, ratio, x, y, gradient, hours) = (Need(OilRise), Need(LossRatio), Need(OilExponent), Need(WindingExponent), Need(Gradient), Need(OilHours));
            var rated = r.Number(Rated);
            var report = r.Text(Report) ?? "";
            if (report.Length > MaxReport) r.Error(Report, L($"najviše {MaxReport} znakova"));
            if (station is not null && rise is { } a && ratio is { } b && x is { } c && y is { } d && gradient is { } e && hours is { } f)
                result.Add(new(r.Index, station, rated, a, b, c, d, e, f, report));
            if (messages.Count >= 100) return result;
        }
        if (result.Count == 0 && messages.Count == 0) messages.Add(new(MessageLevel.Error, Say(Sheet), L("List nema nijedan red sa podacima.")));
        return result;
    }

    public static byte[] Export(IEnumerable<TransformerLine> lines)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Sheet, [Station, Rated, OilRise, LossRatio, OilExponent, WindingExponent, Gradient, OilHours, Report],
            lines.Select(l => (XLCellValue[])[l.Station, l.RatedKva is { } kva ? kva : Blank.Value, l.OilRise, l.LossRatio, l.OilExponent, l.WindingExponent,
                l.HotSpotGradient, l.OilHours, l.Report == "" ? Blank.Value : l.Report]));
        return Save(book);
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjavaju podaci transformatora",
        "Od ovih podataka sistem računa temperaturu namotaja, koliko transformator sme da se optereti i kako će se zagrevati narednih 24 sata.",
        "Uzimaju se iz izveštaja fabričkog ispitivanja (ogled zagrevanja). Transformator koji nije u spisku računa se sa uobičajenim vrednostima.",
        "",
        "Stanica: šifra trafostanice ili napojne stanice u aktivnoj mreži.",
        "Snaga (kVA): nazivna snaga. Može da ostane prazno ako je upisana u registru opreme.",
        "Porast ulja (K): porast temperature ulja na vrhu iznad okoline pri nazivnom opterećenju.",
        "Odnos gubitaka R: gubici pri nazivnom opterećenju podeljeni gubicima praznog hoda.",
        "Eksponent ulja x i eksponent namotaja y: iz izveštaja; obično 0,8 i 1,6 (ONAN), odnosno 0,8 i 1,3 (ONAF).",
        "Gradijent najtoplije tačke (K): koliko je najtoplija tačka namotaja toplija od ulja na vrhu pri nazivnom opterećenju.",
        "Vremenska konstanta ulja (h): obično 3 h za distributivni transformator, 2,5 h za energetski.",
        "Izveštaj: broj i datum izveštaja, da se zna odakle su podaci.",
    ];
}
