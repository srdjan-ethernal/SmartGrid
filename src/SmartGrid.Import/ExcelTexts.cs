using ClosedXML.Excel;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <summary>One text of the system: its Serbian text, by which the code knows it, and its translation.</summary>
public sealed record TextLine(int Row, string Key, string Text);

/// <summary>
/// The texts of the system in one language, for a translator or an engineer of the utility to check: the Serbian text, the
/// English one beside it, and the translation that is changed. The texts are read exactly as written, with their spaces.
/// </summary>
public static class ExcelTexts
{
    private const string Sheet = "Tekstovi";
    public const string KeyColumn = "Srpski tekst (ne menja se)", EnglishColumn = "Engleski", TextColumn = "Prevod";
    public const int MaxText = 4000;

    private static readonly string[] Guide =
    [
        "Tekstovi sistema",
        "U koloni „Prevod“ ispravi tekstove koji ne valjaju, pa vrati datoteku na strani Održavanje servera. Ostale kolone ne menjaj: po srpskom tekstu sistem zna koji je tekst.",
        "Mesta za vrednosti, kao {0} i {1}, moraju da ostanu u prevodu, svako tačno jednom; mogu da promene redosled. Tekst sa pogrešnim mestima se ne prima.",
        "Prazan prevod vraća tekst koji je došao sa sistemom. Redovi koji nisu promenjeni se preskaču.",
    ];

    public static byte[] Export(string language, IEnumerable<(string Key, string English, string Text)> texts)
    {
        using var book = new XLWorkbook();
        WriteGuide(book, Guide);
        Write(book, Sheet, [KeyColumn, EnglishColumn, TextColumn], texts.Select(t => (XLCellValue[])[t.Key, t.English, t.Text]));
        var sheet = book.Worksheet(SheetName(Sheet));
        sheet.Cell(1, 3).Value = $"{L(TextColumn)} ({language})";
        foreach (var c in new[] { 1, 2, 3 })
        {
            sheet.Column(c).Width = 60;
            sheet.Column(c).Style.Alignment.WrapText = true;
        }
        sheet.Column(1).Style.Font.FontColor = XLColor.FromHtml("#555555");
        return Save(book);
    }

    public static (IReadOnlyList<TextLine>? Lines, IReadOnlyList<ImportMessage> Messages) Import(Stream stream)
    {
        var messages = new List<ImportMessage>();
        var lines = Open(stream, messages, Read);
        return (messages.Any(m => m.Level == MessageLevel.Error) ? null : lines, messages);
    }

    private static List<TextLine>? Read(XLWorkbook book, List<ImportMessage> messages)
    {
        if (book.Worksheets.FirstOrDefault(s => Same(s.Name, Sheet) || s.Name == SheetName(Sheet)) is not { } sheet)
        {
            messages.Add(new(MessageLevel.Error, L("Datoteka"), L($"Nema lista „{L(Sheet)}“.")));
            return null;
        }
        var header = sheet.Row(1);
        int Column(string name) => header.CellsUsed().FirstOrDefault(c => Same(c.GetString(), name))?.Address.ColumnNumber ?? 0;
        var (keyAt, textAt) = (Column(KeyColumn), Column(TextColumn));
        if (keyAt == 0 || textAt == 0)
        {
            messages.Add(new(MessageLevel.Error, L(Sheet), L($"Potrebne su kolone „{L(KeyColumn)}“ i „{L(TextColumn)}“.")));
            return null;
        }
        var lines = new List<TextLine>();
        var last = sheet.LastRowUsed()?.RowNumber() ?? 1;
        for (var r = 2; r <= last; r++)
        {
            var key = Raw(sheet.Cell(r, keyAt));
            if (key.Length == 0) continue;
            var text = Raw(sheet.Cell(r, textAt));
            if (text.Length > MaxText) messages.Add(new(MessageLevel.Warning, L($"{L(Sheet)}, red {r}"), L($"Prevod je duži od {MaxText} znakova i nije primljen.")));
            else lines.Add(new(r, key, text));
        }
        return lines;
    }

    /// <summary>The text of a cell as it is, with its spaces; a number as Excel shows it.</summary>
    private static string Raw(IXLCell cell)
    {
        var value = cell.HasFormula ? cell.CachedValue : cell.Value;
        return value.IsBlank ? "" : value.IsText ? value.GetText() : cell.GetFormattedString();
    }
}
