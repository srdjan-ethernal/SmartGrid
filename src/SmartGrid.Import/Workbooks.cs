using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace SmartGrid.Import;

/// <summary>Tables with a header row in an Excel file, read tolerantly and with the place of every mistake.</summary>
internal static class Workbooks
{
    public static readonly (string Text, bool Value)[] YesNo = [("Da", true), ("Ne", false)];

    public static T? Open<T>(Stream stream, List<ImportMessage> messages, Func<XLWorkbook, List<ImportMessage>, T?> read) where T : class
    {
        try
        {
            using var book = new XLWorkbook(stream);
            return read(book, messages);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The library reports damaged and foreign files with many exception types.
            messages.Add(new(MessageLevel.Error, "Datoteka", "Datoteka ne može da se pročita. Potreban je Excel format .xlsx."));
            return null;
        }
    }

    public sealed class Table(IXLWorksheet sheet, string name, int header, Dictionary<string, int> columns, List<ImportMessage> messages)
    {
        public string Name => name;
        public List<ImportMessage> Messages => messages;

        public static Table? Open(XLWorkbook book, string name, List<ImportMessage> messages, params string[] required) =>
            Open(book, name, messages, false, required);

        /// <summary>Returns null without a message when an optional sheet is not there.</summary>
        public static Table? Optional(XLWorkbook book, string name, List<ImportMessage> messages, params string[] required) =>
            Open(book, name, messages, true, required);

        public static bool Exists(XLWorkbook book, string name) => book.Worksheets.Any(s => Key(s.Name) == Key(name));

        private static Table? Open(XLWorkbook book, string name, List<ImportMessage> messages, bool optional, string[] required)
        {
            if (book.Worksheets.FirstOrDefault(s => Key(s.Name) == Key(name)) is not { } sheet)
            {
                if (optional) return null;
                messages.Add(new(MessageLevel.Error, "Datoteka", $"Nedostaje list „{name}“."));
                return null;
            }
            var columns = new Dictionary<string, int>();
            var header = sheet.FirstRowUsed()?.RowNumber() ?? 1;
            foreach (var cell in sheet.Row(header).CellsUsed()) columns.TryAdd(Key(AsText(cell) ?? ""), cell.Address.ColumnNumber);
            var missing = required.Where(c => !columns.ContainsKey(Key(c))).ToList();
            foreach (var column in missing) messages.Add(new(MessageLevel.Error, $"{name}, red {header}", $"Nedostaje kolona „{column}“."));
            return missing.Count > 0 ? null : new Table(sheet, name, header, columns, messages);
        }

        public IEnumerable<Row> Rows()
        {
            var last = sheet.LastRowUsed()?.RowNumber() ?? header;
            for (var i = header + 1; i <= last; i++)
            {
                var row = sheet.Row(i);
                if (columns.Values.Any(c => AsText(row.Cell(c)) is not null)) yield return new Row(this, row);
            }
        }

        public IXLCell? Cell(IXLRow row, string column) => columns.TryGetValue(Key(column), out var i) ? row.Cell(i) : null;
    }

    public sealed class Row(Table table, IXLRow row)
    {
        public int Index => row.RowNumber();

        public IXLCell? Cell(string column) => table.Cell(row, column);

        public string? Text(string column) => table.Cell(row, column) is { } cell ? AsText(cell) : null;

        public double? Number(string column)
        {
            if (table.Cell(row, column) is not { } cell || AsText(cell) is not { } text) return null;
            var value = Value(cell);
            if (value.IsNumber) return value.GetNumber();
            // Exports often contain numbers as text, with either decimal separator.
            if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
                return number;
            Error(column, $"„{text}“ nije broj");
            return null;
        }

        public DateOnly? Date(string column)
        {
            if (table.Cell(row, column) is not { } cell || AsText(cell) is not { } text) return null;
            if (Value(cell) is { IsDateTime: true } value) return DateOnly.FromDateTime(value.GetDateTime());
            string[] formats = ["d.M.yyyy", "d.M.yyyy.", "d. M. yyyy", "d. M. yyyy.", "yyyy-M-d"];
            if (DateOnly.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
            Error(column, $"„{text}“ nije datum. Upiši ga kao 31.12.2020");
            return null;
        }

        public T? Choice<T>(string column, (string Text, T Value)[] options) where T : struct
        {
            if (Text(column) is not { } text) return null;
            foreach (var option in options) if (Key(option.Text) == Key(text)) return option.Value;
            Error(column, $"„{text}“ nije dozvoljeno. Upiši: {string.Join(", ", options.Select(o => o.Text))}");
            return null;
        }

        public void Error(string column, string text) =>
            table.Messages.Add(new(MessageLevel.Error, $"{table.Name}, red {Index}", $"{column}: {text}."));
    }

    private static XLCellValue Value(IXLCell cell) => cell.HasFormula ? cell.CachedValue : cell.Value;

    public static string? AsText(IXLCell cell)
    {
        var value = Value(cell);
        if (value.IsBlank) return null;
        var text = value.IsNumber ? value.GetNumber().ToString(CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Names are compared without case, accents, spaces and units in brackets.</summary>
    public static string Key(string text)
    {
        var bracket = text.IndexOf('(');
        var plain = (bracket > 0 ? text[..bracket] : text).ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        // The two stages of a protection, I> and I>>, differ in nothing else.
        return new string([.. plain.Where(c => char.IsLetterOrDigit(c) || c == '>')]);
    }

    public static void Write(XLWorkbook book, string name, string[] header, IEnumerable<XLCellValue[]> rows, params (string Column, string Options)[] lists)
    {
        var sheet = book.AddWorksheet(name);
        for (var c = 0; c < header.Length; c++)
        {
            sheet.Cell(1, c + 1).Value = header[c];
            sheet.Column(c + 1).Width = Math.Max(12, header[c].Length + 3);
        }
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#e6edf6");
        sheet.SheetView.FreezeRows(1);
        var r = 2;
        foreach (var row in rows)
        {
            for (var c = 0; c < row.Length; c++) sheet.Cell(r, c + 1).Value = row[c];
            r++;
        }
        foreach (var (column, options) in lists)
        {
            var c = Array.IndexOf(header, column) + 1;
            sheet.Range(2, c, Math.Max(r, 2000), c).CreateDataValidation().List($"\"{options}\"", true);
        }
    }

    public static string Name<T>((string Text, T Value)[] options, T value) => options.First(o => EqualityComparer<T>.Default.Equals(o.Value, value)).Text;
    public static string Names<T>((string Text, T Value)[] options) => string.Join(",", options.Select(o => o.Text));

    public static void WriteGuide(XLWorkbook book, string[] lines)
    {
        var guide = book.AddWorksheet("Uputstvo");
        for (var i = 0; i < lines.Length; i++) guide.Cell(i + 1, 1).Value = lines[i];
        guide.Column(1).Width = 110;
        guide.Column(1).Style.Alignment.WrapText = true;
        guide.Cell(1, 1).Style.Font.Bold = true;
    }

    public static byte[] Save(XLWorkbook book)
    {
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    }
}
