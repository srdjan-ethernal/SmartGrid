using ClosedXML.Excel;
using SmartGrid.Core;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>One metering point from the billing system: its number, and the station and the 0.4 kV feeder that supply it. No personal data.</summary>
/// <param name="Feeder">Empty when it is not known.</param>
/// <param name="X">Place of the connection on the map, in the units of the network; null when it is not known.</param>
/// <param name="Phase">L1, L2, L3 or 3F; empty when it is not known.</param>
public sealed record MeteringLine(int Row, string Number, string Station, string Feeder = "", double? X = null, double? Y = null, string Phase = "");

/// <summary>Reads and writes the list of metering points.</summary>
public static class ExcelMeteringPoints
{
    private const string Sheet = "Merna mesta";
    private const string FeederColumn = "Izvod 0,4 kV", XColumn = "Mapa X", YColumn = "Mapa Y", PhaseColumn = "Faza";
    private static readonly string[] Required = ["Merno mesto", "Stanica"];

    public static (IReadOnlyList<MeteringLine>? Lines, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var lines = Open(stream, messages, Read);
        return (messages.Any(m => m.Level == MessageLevel.Error) ? null : lines, messages);
    }

    private static List<MeteringLine>? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (Table.Open(book, Sheet, messages, Required) is not { } table) return null;
        var lines = new List<MeteringLine>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in table.Rows())
        {
            var (number, station) = (r.Text("Merno mesto"), r.Text("Stanica"));
            if (number is null) r.Error("Merno mesto", L("nedostaje vrednost"));
            else if (!seen.TryAdd(number, r.Index)) r.Error("Merno mesto", L($"„{number}“ već postoji u redu {seen[number]}"));
            if (station is null) r.Error("Stanica", L("nedostaje vrednost"));
            var (x, y) = (r.Number(XColumn), r.Number(YColumn));
            if ((x is null) != (y is null)) r.Error(x is null ? XColumn : YColumn, L("upiši obe koordinate ili nijednu"));
            var phaseText = r.Text(PhaseColumn);
            var phase = PhaseBalance.Parse(phaseText);
            if (phaseText is not null && phase == MeterPhase.Unknown) r.Error(PhaseColumn, L($"„{phaseText}“: upiši L1, L2, L3 ili 3F za trofazno merno mesto"));
            if (number is not null && station is not null) lines.Add(new(r.Index, number, station, r.Text(FeederColumn) ?? "", x, y, PhaseBalance.Text(phase)));
            // A file with thousands of mistakes says nothing more after the first hundred.
            if (messages.Count >= 100) break;
        }
        if (lines.Count == 0 && messages.Count == 0) messages.Add(new(MessageLevel.Error, Say(Sheet), L("List nema nijedan red sa podacima.")));
        return lines;
    }

    public static byte[] Export(IEnumerable<MeteringLine> lines)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Sheet, [.. Required, FeederColumn, XColumn, YColumn, PhaseColumn],
            lines.Select(l => (XLCellValue[])[l.Number, l.Station, l.Feeder == "" ? Blank.Value : l.Feeder, l.X is { } x ? x : Blank.Value, l.Y is { } y ? y : Blank.Value,
                l.Phase == "" ? Blank.Value : l.Phase]), (PhaseColumn, "L1,L2,L3,3F"));
        return Save(book);
    }

    private static readonly string[] Guide =
    [
        "Kako se popunjava spisak mernih mesta",
        "Na listu „Merna mesta“ svaki red je jedno merno mesto. Nazivi lista i kolona moraju da ostanu isti.",
        "",
        "Merno mesto: broj mernog mesta iz obračuna, isti onaj koji šalju pametna brojila i kontakt centar.",
        "Stanica: šifra trafostanice u aktivnoj mreži iz koje se merno mesto napaja.",
        "Izvod 0,4 kV: oznaka niskonaponskog izvoda te stanice, ista kao u datoteci mreže. Može da ostane prazno. Kada je upisan, prijave i brojila pokazuju koji je izvod bez napona, a ne samo koja je stanica.",
        "",
        "Mapa X i Mapa Y: mesto priključka (kućnog priključnog ormana) na mapi, u istim jedinicama kao mreža (stepeni WGS 84 ili metri). Može da ostane prazno. Kada je upisano, prijava sa tim mernim mestom dobija tačku na mapi.",
        "Faza: na koju fazu je priključeno monofazno merno mesto (L1, L2 ili L3; prima se i R, S, T), ili 3F za trofazno. Može da ostane prazno. Kada je upisano, strana Neravnoteža faza pokazuje stanice čije su faze nejednako opterećene i predlaže koja merna mesta prebaciti.",
        "Uvoz zamenjuje ceo dosadašnji spisak. Merna mesta čija stanica ne postoji u mreži ne uvoze se i navode se posle uvoza.",
        "Imena, adrese i drugi lični podaci ne upisuju se ovde. Sistemu nisu potrebni.",
    ];
}
