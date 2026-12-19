using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using SmartGrid.Core;
using static SmartGrid.Import.Workbooks;

namespace SmartGrid.Import;

/// <param name="Time">When the existing system had this state. Null when the file does not say.</param>
public sealed record ExternalState(IReadOnlyList<ExternalPosition> Positions, DateTime? Time);

/// <summary>
/// Positions of switches exported from the existing control system: an Excel table or a CSV file with the columns
/// Oznaka and Stanje, and optionally Vreme. Most systems can produce one of the two without programming.
/// </summary>
public static class ExternalStateFile
{
    public const string Sheet = "Stanje";

    private static (string Text, bool Value)[] States =>
    [
        ("Uključen", true), ("Isključen", false), ("Uklj", true), ("Isklj", false), ("Zatvoren", true), ("Otvoren", false),
        ("1", true), ("0", false), ("On", true), ("Off", false), ("Closed", true), ("Open", false), (L("Uključen"), true), (L("Isključen"), false),
    ];

    private static readonly string[] TimeFormats =
    [
        "d.M.yyyy H:mm:ss", "d.M.yyyy. H:mm:ss", "d.M.yyyy H:mm", "d.M.yyyy. H:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm",
    ];

    public static (ExternalState? State, IReadOnlyList<ImportMessage> Messages) Read(Stream stream, string fileName)
    {
        var messages = new List<ImportMessage>();
        var rows = Path.GetExtension(fileName).ToLowerInvariant() is ".csv" or ".txt" ? ReadCsv(stream, messages) : Open(stream, messages, ReadExcel);
        if (rows is null) return (null, messages);

        var positions = new List<ExternalPosition>();
        var states = new Dictionary<string, (bool Closed, int Row)>(StringComparer.OrdinalIgnoreCase);
        DateTime? time = null;
        foreach (var (row, id, stateText, timeText) in rows)
        {
            var place = rows is CsvRows ? L($"red {row}") : L($"{Say(Sheet)}, red {row}");
            if (id is null) { messages.Add(new(MessageLevel.Error, place, L("Oznaka: nedostaje vrednost."))); continue; }
            if (stateText is null) { messages.Add(new(MessageLevel.Error, place, L("Stanje: nedostaje vrednost."))); continue; }
            var state = States.FirstOrDefault(s => Key(s.Text) == Key(stateText));
            if (state.Text is null)
            {
                messages.Add(new(MessageLevel.Error, place, L($"Stanje: „{stateText}“ nije dozvoljeno. Upiši Uključen ili Isključen.")));
                continue;
            }
            if (timeText is not null)
            {
                if (ParseTime(timeText) is { } at) time = time is null || at > time ? at : time;
                else messages.Add(new(MessageLevel.Error, place, L($"Vreme: „{timeText}“ nije vreme. Upiši ga kao 31.12.2026 14:05:00.")));
            }
            if (states.TryGetValue(id, out var earlier))
            {
                if (earlier.Closed != state.Value)
                    messages.Add(new(MessageLevel.Error, place, L($"Aparat {id} je već naveden u redu {earlier.Row}, sa drugim stanjem.")));
                continue;
            }
            states[id] = (state.Value, row);
            positions.Add(new(id, state.Value, row));
        }
        if (positions.Count == 0 && messages.Count == 0) messages.Add(new(MessageLevel.Error, L("Datoteka"), L("Datoteka ne sadrži nijedan aparat.")));
        if (time is null && positions.Count > 0)
            messages.Add(new(MessageLevel.Warning, L("Datoteka"), L("Datoteka nema kolonu Vreme, pa se poredi sa trenutnim stanjem.")));
        return messages.Any(m => m.Level == MessageLevel.Error) ? (null, messages) : (new(positions, time), messages);
    }

    /// <summary>The same table filled with this system's state: an example of the format for the other side.</summary>
    /// <param name="closed">Positions by switch number. Switches of the supply network are included when their positions are given too.</param>
    public static byte[] Export(GridModel model, bool[] closed, DateTime time) =>
        Export(Enumerable.Range(0, closed.Length).Where(model.IsOperable).Select(sw => new object?[] { model.SwitchId(sw), closed[sw] ? L("Uključen") : L("Isključen"), time }));

    internal static byte[] Export(IEnumerable<object?[]> rows) => ExcelTables.Export(new ExcelSheet(Sheet, ["Oznaka", "Stanje", "Vreme"], rows));

    private sealed class CsvRows : List<(int, string?, string?, string?)>;

    private static List<(int Row, string? Id, string? State, string? Time)>? ReadExcel(XLWorkbook book, List<ImportMessage> messages)
    {
        var name = Table.Exists(book, Sheet) ? Sheet : book.Worksheets.First().Name;
        if (Table.Open(book, name, messages, "Oznaka", "Stanje") is not { } table) return null;
        return [.. table.Rows().Select(r => (r.Index, r.Text("Oznaka"), r.Text("Stanje"), TimeText(table, r)))];
    }

    private static string? TimeText(Table table, Row row)
    {
        if (row.Cell("Vreme") is not { } cell || AsText(cell) is not { } text) return null;
        var value = cell.HasFormula ? cell.CachedValue : cell.Value;
        return value.IsDateTime ? value.GetDateTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : text;
    }

    private static CsvRows? ReadCsv(Stream stream, List<ImportMessage> messages)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        var first = lines.FindIndex(l => !string.IsNullOrWhiteSpace(l));
        if (first < 0)
        {
            messages.Add(new(MessageLevel.Error, L("Datoteka"), L("Datoteka je prazna.")));
            return null;
        }
        var separator = new[] { ';', '\t', ',' }.MaxBy(c => lines[first].Count(x => x == c));
        var header = Split(lines[first], separator).Select(Key).ToList();
        int Column(string name) => header.IndexOf(Key(name)) is var found and >= 0 ? found : header.IndexOf(Key(L(name)));
        var (id, state, time) = (Column("Oznaka"), Column("Stanje"), Column("Vreme"));
        foreach (var (column, name) in new[] { (id, "Oznaka"), (state, "Stanje") })
            if (column < 0) messages.Add(new(MessageLevel.Error, L($"red {first + 1}"), L($"Nedostaje kolona „{L(name)}“.")));
        if (id < 0 || state < 0) return null;

        var rows = new CsvRows();
        for (var i = first + 1; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            var cells = Split(lines[i], separator);
            string? At(int c) => c >= 0 && c < cells.Count && cells[c].Trim() is { Length: > 0 } v ? v : null;
            rows.Add((i + 1, At(id), At(state), At(time)));
        }
        return rows;
    }

    /// <summary>Fields may be quoted, with doubled quotes inside.</summary>
    private static List<string> Split(string line, char separator)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == separator) { cells.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(c);
        }
        cells.Add(cell.ToString());
        return cells;
    }

    private static DateTime? ParseTime(string text) =>
        DateTime.TryParseExact(text.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
}
