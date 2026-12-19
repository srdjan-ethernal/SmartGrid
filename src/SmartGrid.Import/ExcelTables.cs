using ClosedXML.Excel;

namespace SmartGrid.Import;

public sealed record ExcelSheet(string Name, string[] Header, IEnumerable<object?[]> Rows);

/// <summary>Plain tables for reports.</summary>
public static class ExcelTables
{
    public static byte[] Export(params ExcelSheet[] sheets)
    {
        using var book = new XLWorkbook();
        foreach (var sheet in sheets) Add(book, sheet);
        return Workbooks.Save(book);
    }

    internal static void Add(XLWorkbook book, ExcelSheet sheet)
    {
        Workbooks.Write(book, sheet.Name, sheet.Header, sheet.Rows.Select(row => row.Select(Cell).ToArray()));
        book.Worksheet(Workbooks.SheetName(sheet.Name)).Columns().AdjustToContents(1, 200, 12, 60);
    }

    private static XLCellValue Cell(object? value) => value switch
    {
        null => Blank.Value,
        int number => number,
        long number => number,
        double number => double.IsFinite(number) ? number : Blank.Value,
        DateTime time => time,
        DateOnly day => day.ToDateTime(default),
        _ => value.ToString() ?? "",
    };
}
