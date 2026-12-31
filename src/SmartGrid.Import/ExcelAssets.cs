using System.Globalization;
using ClosedXML.Excel;
using SmartGrid.Core;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>One row of the equipment list. Null means that the cell is empty.</summary>
public sealed record AssetLine(int Row, string Code, AssetKind? Kind, AssetStatus? Status, string? Name, string? Element, string? Location,
    string? Manufacturer, string? Type, string? Serial, int? YearMade, DateOnly? InstalledOn, DateOnly? RetiredOn,
    double? RatedValue, double? LengthKm, string? Note, DateOnly? RatedOn, int? Rating);

/// <summary>Reads and writes the list of equipment.</summary>
public static class ExcelAssets
{
    private const string Sheet = "Oprema";

    // In Serbian, as the code names them: Workbooks writes them in the language of the installation and reads either.
    private static (string Text, AssetKind Value)[] Kinds => [.. Enum.GetValues<AssetKind>().Select(k => (Lang.In(Lang.Source, () => k.Text()), k))];
    private static (string Text, AssetStatus Value)[] States => [.. Enum.GetValues<AssetStatus>().Select(s => (Lang.In(Lang.Source, () => s.Text()), s))];

    private static readonly string[] Header =
    [
        "Inventarski broj", "Vrsta", "Status", "Naziv", "Element", "Lokacija", "Proizvođač", "Tip", "Serijski broj", "Godina proizvodnje",
        "U pogonu od", "Rashodovano", "Naznačena vrednost", "Dužina (km)", "Napomena", "Datum pregleda", "Ocena (1-5)",
    ];

    public static (IReadOnlyList<AssetLine>? Lines, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var lines = Open(stream, messages, Read);
        return (messages.Any(m => m.Level == MessageLevel.Error) ? null : lines, messages);
    }

    private static List<AssetLine>? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (Table.Open(book, Sheet, messages, "Inventarski broj", "Vrsta") is not { } table) return null;
        var lines = new List<AssetLine>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in table.Rows())
        {
            var code = r.Text("Inventarski broj");
            if (code is null) r.Error("Inventarski broj", L("nedostaje vrednost"));
            else if (!seen.TryAdd(code, r.Index)) r.Error("Inventarski broj", L($"„{code}“ već postoji u redu {seen[code]}"));
            lines.Add(new(r.Index, code ?? "", r.Choice("Vrsta", Kinds), r.Choice("Status", States), r.Text("Naziv"), r.Text("Element"), r.Text("Lokacija"),
                r.Text("Proizvođač"), r.Text("Tip"), r.Text("Serijski broj"), Whole(r, "Godina proizvodnje"), r.Date("U pogonu od"), r.Date("Rashodovano"),
                r.Number("Naznačena vrednost"), r.Number("Dužina (km)"), r.Text("Napomena"), r.Date("Datum pregleda"), Whole(r, "Ocena (1-5)")));
        }
        if (lines.Count == 0) messages.Add(new(MessageLevel.Error, Say(Sheet), L("List nema nijedan red sa podacima.")));
        return lines;

        static int? Whole(Row r, string column)
        {
            if (r.Number(column) is not { } value) return null;
            if (value == Math.Floor(value) && Math.Abs(value) < int.MaxValue) return (int)value;
            r.Error(column, L("mora da bude ceo broj"));
            return null;
        }
    }

    /// <param name="reports">Sheets that are only there to be read. The import ignores them.</param>
    public static byte[] Export(IEnumerable<AssetLine> lines, params ExcelSheet[] reports)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Sheet, Header, lines.Select(l => (XLCellValue[])
        [
            l.Code, l.Kind?.Text() ?? "", l.Status?.Text() ?? "", Text(l.Name), Text(l.Element), Text(l.Location), Text(l.Manufacturer), Text(l.Type), Text(l.Serial),
            Number(l.YearMade), Date(l.InstalledOn), Date(l.RetiredOn), Number(l.RatedValue), Number(l.LengthKm), Text(l.Note), Date(l.RatedOn), Number(l.Rating),
        ]), ("Vrsta", Names(Kinds)), ("Status", Names(States)));
        foreach (var column in (string[])["U pogonu od", "Rashodovano", "Datum pregleda"])
            book.Worksheet(Workbooks.SheetName(Sheet)).Column(Array.IndexOf(Header, column) + 1).Style.DateFormat.Format = "dd.mm.yyyy.";
        foreach (var report in reports) ExcelTables.Add(book, report);
        return Save(book);

        static XLCellValue Text(string? text) => string.IsNullOrEmpty(text) ? Blank.Value : text;
        static XLCellValue Number(double? number) => number is { } n ? n : Blank.Value;
        static XLCellValue Date(DateOnly? date) => date is { } d ? d.ToDateTime(default) : Blank.Value;
    }

    private static string[] Guide =>
    [
        "Kako se popunjava spisak opreme",
        "Na listu „Oprema“ svaki red je jedan komad opreme. Nazivi lista i kolona moraju da ostanu isti. Ostale listove uvoz ne čita.",
        "",
        "Inventarski broj je obavezan i po njemu se oprema prepoznaje. Ako broj već postoji, podaci se dopunjuju, a ako ne postoji, dodaje se nova oprema.",
        "Prazna ćelija ne briše postojeći podatak. Oprema koje nema u datoteci ostaje kakva jeste.",
        "",
        L($"Vrsta: {string.Join(", ", Kinds.Select(k => L(k.Text)))}. Obavezna je za novu opremu."),
        L($"Status: {string.Join(", ", States.Select(s => L(s.Text)))}. Prazno za novu opremu znači „U pogonu“."),
        "Element: šifra stanice, deonice ili aparata u aktivnoj mreži. Kabl i nadzemni vod idu na deonicu, prekidač i rastavljač na aparat, a transformator i stanica na stanicu. Za opremu koja nije deo mreže upiši Lokaciju.",
        "Naznačena vrednost: za transformator snaga u kVA, a za vodove i aparate struja u A.",
        "Datum pregleda i Ocena: poslednji pregled, ako je poznat. Ocena je od 1 (neupotrebljivo) do 5 (kao novo). Upisuju se zajedno.",
        "Nepoznat podatak ostavi prazan. Nemoj da upisuješ procenu, jer se iz ovih podataka računaju stanje i rizik.",
    ];
}
