using ClosedXML.Excel;

namespace SmartGrid.Import;

public sealed record ExcelSheet(string Name, string[] Header, IEnumerable<object?[]> Rows);

/// <summary>Plain tables for reports.</summary>
public static class ExcelTables
{
    public static byte[] Export(params ExcelSheet[] sheets)
    {
        using var book = new XLWorkbook();
        foreach (var sheet in sheets)
        {
            Workbooks.Write(book, sheet.Name, sheet.Header, sheet.Rows.Select(row => row.Select(Cell).ToArray()));
            var written = book.Worksheet(sheet.Name);
            written.Columns().AdjustToContents(1, 200, 12, 60);
        }
        return Workbooks.Save(book);
    }

    private static XLCellValue Cell(object? value) => value switch
    {
        null => Blank.Value,
        int number => number,
        long number => number,
        double number => double.IsFinite(number) ? number : Blank.Value,
        DateTime time => time,
        _ => value.ToString() ?? "",
    };
}
